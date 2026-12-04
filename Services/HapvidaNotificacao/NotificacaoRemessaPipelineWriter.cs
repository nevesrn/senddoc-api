using System.Globalization;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;
using SendDoc.Api.Services.HapvidaBoletos;

namespace SendDoc.Api.Services.HapvidaNotificacao;

/// <summary>
/// Split + SQL portal (mesmo fluxo pos-download do monitor 115).
/// </summary>
public static class NotificacaoRemessaPipelineWriter
{
    private static readonly Regex NtNameRegex = new(
        @"^NT_(\d+)_(\d+)_(\d+)(?:_(?:PJ|PME))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string? TryExtrairDiaPastaDoCaminho(string? caminho)
    {
        if (string.IsNullOrWhiteSpace(caminho)) return null;
        var parts = caminho.Replace('/', '\\').Split('\\');
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (!parts[i].Equals("Notificacao", StringComparison.OrdinalIgnoreCase))
                continue;
            var dia = parts[i + 1];
            if (dia.Length == 8 && dia.All(char.IsDigit))
                return dia;
        }
        return null;
    }

    public static bool TryParseNt(string fileName, out string remessa, out string nuArquivo, out string empresa, out string tipo)
    {
        remessa = nuArquivo = empresa = tipo = "";
        var nome = Path.GetFileNameWithoutExtension(fileName)?.Trim();
        if (string.IsNullOrWhiteSpace(nome) || !nome.StartsWith("NT_", StringComparison.OrdinalIgnoreCase))
            return false;

        var m = NtNameRegex.Match(nome);
        if (!m.Success) return false;

        empresa = m.Groups[1].Value;
        nuArquivo = m.Groups[2].Value;
        remessa = m.Groups[3].Value;
        if (nome.EndsWith("_PME", StringComparison.OrdinalIgnoreCase)) tipo = "PME";
        else if (nome.EndsWith("_PJ", StringComparison.OrdinalIgnoreCase)) tipo = "PJ";
        else tipo = "PF";
        return true;
    }

    public static DateTime DtDownloadFromDiaPasta(string diaPasta)
    {
        if (DateTime.TryParseExact(diaPasta, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return DateTime.SpecifyKind(dt.AddHours(12), DateTimeKind.Unspecified);
        return DateTime.UtcNow;
    }

    public static async Task<NotificacaoPipelineWriteResult> ProcessarArquivoAsync(
        SqlConnection cn,
        string caminhoTxt,
        string raiz,
        string diaPasta,
        string? caminhoZip,
        DateTime? dtDownload,
        CancellationToken ct = default)
    {
        caminhoTxt = HapvidaArquivoTxtMetadata.ResolveReadablePath(caminhoTxt) ?? caminhoTxt;
        if (!File.Exists(caminhoTxt))
            throw new FileNotFoundException("Arquivo NT nao encontrado.", caminhoTxt);

        var nomeOriginal = Path.GetFileName(caminhoTxt);
        if (!TryParseNt(nomeOriginal, out var remessa, out var nuArquivo, out var empresa, out var tipoArquivo))
            throw new InvalidOperationException("Nome fora do padrao NT_*: " + nomeOriginal);

        if (!string.IsNullOrWhiteSpace(caminhoZip))
            caminhoZip = HapvidaArquivoTxtMetadata.ResolveReadablePath(caminhoZip) ?? caminhoZip;

        var split = NotificacaoSplitService.Processar(caminhoTxt, raiz, tipoArquivo, caminhoZip, diaPasta);
        var dtDown = dtDownload ?? DtDownloadFromDiaPasta(diaPasta);

        await using var tx = cn.BeginTransaction();
        var remessaId = await cn.ExecuteScalarAsync<long>(@"
MERGE dbo.Notificacao_Remessa_Aprovacao AS tgt
USING (SELECT @NuRemessa AS NuRemessa, @NuArquivo AS NuArquivo) AS src
   ON tgt.NuRemessa = src.NuRemessa AND tgt.NuArquivo = src.NuArquivo
WHEN MATCHED THEN
    UPDATE SET
        CodEmpresa = @CodEmpresa,
        TipoArquivo = @TipoArquivo,
        NomeOriginal = @NomeOriginal,
        CaminhoRecebido = @CaminhoRecebido,
        CaminhoPipelineBase = @CaminhoPipelineBase,
        QtdTotal = @QtdTotal,
        QtdEmail = @QtdEmail,
        QtdImpresso = @QtdImpresso,
        QtdErro = @QtdErro,
        MensagemStatus = COALESCE(@MensagemStatus, tgt.MensagemStatus)
WHEN NOT MATCHED THEN
    INSERT (NuRemessa, NuArquivo, CodEmpresa, TipoArquivo, NomeOriginal, CaminhoRecebido,
            CaminhoPipelineBase, StatusPortal, QtdTotal, QtdEmail, QtdImpresso, QtdErro,
            DtDownload, MensagemStatus)
    VALUES (@NuRemessa, @NuArquivo, @CodEmpresa, @TipoArquivo, @NomeOriginal, @CaminhoRecebido,
            @CaminhoPipelineBase, 'AguardandoAprovacao', @QtdTotal, @QtdEmail, @QtdImpresso, @QtdErro,
            @DtDownload, @MensagemStatus);

SELECT Id FROM dbo.Notificacao_Remessa_Aprovacao
 WHERE NuRemessa = @NuRemessa AND NuArquivo = @NuArquivo;",
            new
            {
                NuRemessa = remessa,
                NuArquivo = nuArquivo,
                CodEmpresa = empresa,
                TipoArquivo = tipoArquivo,
                NomeOriginal = nomeOriginal,
                CaminhoRecebido = split.CaminhoRecebido,
                CaminhoPipelineBase = split.PipelineBaseDir,
                split.QtdTotal,
                split.QtdEmail,
                split.QtdImpresso,
                split.QtdErro,
                DtDownload = dtDown,
                MensagemStatus = split.QtdErro > 0
                    ? (object?)($"Split concluido com {split.QtdErro} registro(s) em Erros.")
                    : null
            }, tx);

        await UpsertArquivoAsync(cn, tx, remessaId, "Recebido", nomeOriginal, split.CaminhoRecebido, split.QtdTotal);
        if (!string.IsNullOrEmpty(split.CaminhoZip))
            await UpsertArquivoAsync(cn, tx, remessaId, "Zip", Path.GetFileName(split.CaminhoZip), split.CaminhoZip, 1);
        if (!string.IsNullOrEmpty(split.CaminhoEmail))
            await UpsertArquivoAsync(cn, tx, remessaId, "Email", Path.GetFileName(split.CaminhoEmail), split.CaminhoEmail, split.QtdEmail);
        if (!string.IsNullOrEmpty(split.CaminhoImpresso))
            await UpsertArquivoAsync(cn, tx, remessaId, "Impresso", Path.GetFileName(split.CaminhoImpresso), split.CaminhoImpresso, split.QtdImpresso);
        if (!string.IsNullOrEmpty(split.CaminhoErro))
            await UpsertArquivoAsync(cn, tx, remessaId, "Erro", Path.GetFileName(split.CaminhoErro), split.CaminhoErro, split.QtdErro);

        tx.Commit();

        return new NotificacaoPipelineWriteResult(
            remessa, nuArquivo, tipoArquivo, split.QtdTotal, split.QtdEmail, split.QtdImpresso, split.QtdErro);
    }

    private static Task UpsertArquivoAsync(
        SqlConnection cn,
        SqlTransaction tx,
        long remessaId,
        string tipoSaida,
        string nomeArquivo,
        string? caminho,
        int qtdRegistros)
    {
        return cn.ExecuteAsync(@"
MERGE dbo.Notificacao_Remessa_Arquivo AS tgt
USING (SELECT @RemessaId AS RemessaId, @TipoSaida AS TipoSaida, @NomeArquivo AS NomeArquivo) AS src
   ON tgt.RemessaId = src.RemessaId AND tgt.TipoSaida = src.TipoSaida AND tgt.NomeArquivo = src.NomeArquivo
WHEN MATCHED THEN
    UPDATE SET CaminhoArquivo = @CaminhoArquivo, QtdRegistros = @QtdRegistros, DtCriacao = SYSUTCDATETIME()
WHEN NOT MATCHED THEN
    INSERT (RemessaId, TipoSaida, NomeArquivo, CaminhoArquivo, QtdRegistros)
    VALUES (@RemessaId, @TipoSaida, @NomeArquivo, @CaminhoArquivo, @QtdRegistros);",
            new
            {
                RemessaId = remessaId,
                TipoSaida = tipoSaida,
                NomeArquivo = nomeArquivo,
                CaminhoArquivo = string.IsNullOrWhiteSpace(caminho) ? null : caminho,
                QtdRegistros = qtdRegistros
            }, tx);
    }
}

public sealed record NotificacaoPipelineWriteResult(
    string NuRemessa,
    string NuArquivo,
    string TipoArquivo,
    int QtdTotal,
    int QtdEmail,
    int QtdImpresso,
    int QtdErro);
