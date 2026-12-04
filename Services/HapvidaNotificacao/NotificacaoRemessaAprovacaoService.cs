using Dapper;
using Microsoft.Data.SqlClient;
using SendDoc.Api.Services.HapvidaBoletos;

namespace SendDoc.Api.Services.HapvidaNotificacao;

public interface INotificacaoRemessaAprovacaoService
{
    Task<object> ListarAsync(string? q, string? tipo, string? status, DateTime? downloadDe, DateTime? downloadAte, int page, int pageSize, CancellationToken ct);
    Task<object?> ObterAsync(string nuRemessa, string nuArquivo, CancellationToken ct);
    Task<object> AprovarAsync(string nuRemessa, string nuArquivo, string operador, CancellationToken ct);
    Task<object> RejeitarAsync(string nuRemessa, string nuArquivo, string? mensagem, string operador, CancellationToken ct);
    Task<object> LiberarEnvioAsync(string nuRemessa, string nuArquivo, string operador, CancellationToken ct);
    Task<object> ReprocessarSplitAsync(string nuRemessa, string nuArquivo, string operador, CancellationToken ct);
}

public sealed class NotificacaoRemessaAprovacaoService : INotificacaoRemessaAprovacaoService
{
    private readonly IConfiguration _cfg;

    public NotificacaoRemessaAprovacaoService(IConfiguration cfg) => _cfg = cfg;

    public async Task<object> ListarAsync(string? q, string? tipo, string? status, DateTime? downloadDe, DateTime? downloadAte, int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var offset = (page - 1) * pageSize;
        var term = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        var tipoNorm = NormalizeTipo(tipo);
        var statusNorm = string.IsNullOrWhiteSpace(status) ? null : status.Trim();
        var downDe = downloadDe?.Date;
        var downAte = downloadAte?.Date;

        await using var cn = Open();
        const string where = @"
WHERE (@q IS NULL OR r.NuRemessa LIKE '%' + @q + '%'
       OR r.NuArquivo LIKE '%' + @q + '%'
       OR r.NomeOriginal LIKE '%' + @q + '%')
  AND (@tipo IS NULL OR r.TipoArquivo = @tipo)
  AND (@status IS NULL OR r.StatusPortal = @status)
  AND (@downDe IS NULL OR CAST(r.DtDownload AS DATE) >= @downDe)
  AND (@downAte IS NULL OR CAST(r.DtDownload AS DATE) <= @downAte)";

        var total = await cn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.Notificacao_Remessa_Aprovacao r " + where,
            new { q = term, tipo = tipoNorm, status = statusNorm, downDe, downAte });

        var items = (await cn.QueryAsync<NotificacaoRemessaListRow>(@"
SELECT r.Id, r.NuRemessa, r.NuArquivo, r.CodEmpresa, r.TipoArquivo, r.NomeOriginal,
       r.StatusPortal, r.QtdTotal, r.QtdEmail, r.QtdImpresso, r.QtdErro,
       r.DtDownload, r.DtAprovacao, r.DtLiberacaoEnvio, r.MensagemStatus,
       r.CaminhoPipelineBase
  FROM dbo.Notificacao_Remessa_Aprovacao r
" + where + @"
 ORDER BY r.DtDownload DESC
 OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY",
            new { q = term, tipo = tipoNorm, status = statusNorm, downDe, downAte, offset, pageSize })).ToList();

        return new { total, page, pageSize, items };
    }

    public async Task<object?> ObterAsync(string nuRemessa, string nuArquivo, CancellationToken ct)
    {
        await using var cn = Open();
        var remessa = await cn.QueryFirstOrDefaultAsync<NotificacaoRemessaListRow>(@"
SELECT r.Id, r.NuRemessa, r.NuArquivo, r.CodEmpresa, r.TipoArquivo, r.NomeOriginal,
       r.CaminhoRecebido, r.CaminhoPipelineBase, r.StatusPortal,
       r.QtdTotal, r.QtdEmail, r.QtdImpresso, r.QtdErro,
       r.DtDownload, r.DtAprovacao, r.DtLiberacaoEnvio, r.MensagemStatus,
       r.CaminhoEntrada101, r.HashEntrada101, r.DtCopiaEntrada101,
       r.ReprocessSplitPendente, r.DtReprocessSplitSolicitado
  FROM dbo.Notificacao_Remessa_Aprovacao r
 WHERE r.NuRemessa = @NuRemessa AND r.NuArquivo = @NuArquivo",
            new { NuRemessa = nuRemessa.Trim(), NuArquivo = nuArquivo.Trim() });

        if (remessa is null) return null;

        var arquivos = (await cn.QueryAsync<NotificacaoRemessaArquivoRow>(@"
SELECT Id, TipoSaida, NomeArquivo, CaminhoArquivo, QtdRegistros, DtCriacao
  FROM dbo.Notificacao_Remessa_Arquivo
 WHERE RemessaId = @Id
 ORDER BY TipoSaida, NomeArquivo",
            new { remessa.Id })).ToList();

        return new { remessa, arquivos };
    }

    public async Task<object> AprovarAsync(string nuRemessa, string nuArquivo, string operador, CancellationToken ct)
    {
        await using var cn = Open();
        var row = await ObterRemessaRowAsync(cn, nuRemessa, nuArquivo);
        if (row is null) throw new KeyNotFoundException("Remessa/arquivo nao encontrado.");

        var st = row.StatusPortal.Trim();
        if (st is "LiberadoEnvio" or "Enviado" or "Finalizado")
            throw new InvalidOperationException("Remessa ja liberada ou encerrada.");
        if (st is "Rejeitado")
            throw new InvalidOperationException("Remessa rejeitada — reabra antes de aprovar.");
        if (row.QtdEmail <= 0)
            throw new InvalidOperationException("Nao ha registros de e-mail para envio (QtdEmail=0).");
        await EnsureEmailArquivoMetadataAsync(cn, row);

        await cn.ExecuteAsync(@"
UPDATE dbo.Notificacao_Remessa_Aprovacao
   SET StatusPortal = 'Aprovado',
       DtAprovacao = SYSUTCDATETIME(),
       MensagemStatus = @msg
 WHERE NuRemessa = @NuRemessa AND NuArquivo = @NuArquivo",
            new
            {
                NuRemessa = nuRemessa.Trim(),
                NuArquivo = nuArquivo.Trim(),
                msg = $"Aprovado por {operador}."
            });

        return new { nuRemessa, nuArquivo, statusPortal = "Aprovado" };
    }

    public async Task<object> RejeitarAsync(string nuRemessa, string nuArquivo, string? mensagem, string operador, CancellationToken ct)
    {
        await using var cn = Open();
        var row = await ObterRemessaRowAsync(cn, nuRemessa, nuArquivo);
        if (row is null) throw new KeyNotFoundException("Remessa/arquivo nao encontrado.");

        if (StatusEncerrado(row.StatusPortal))
            throw new InvalidOperationException("Remessa ja liberada ou encerrada.");

        var msg = string.IsNullOrWhiteSpace(mensagem)
            ? $"Rejeitado por {operador}."
            : mensagem.Trim();

        await cn.ExecuteAsync(@"
UPDATE dbo.Notificacao_Remessa_Aprovacao
   SET StatusPortal = 'Rejeitado',
       MensagemStatus = @msg
 WHERE NuRemessa = @NuRemessa AND NuArquivo = @NuArquivo",
            new { NuRemessa = nuRemessa.Trim(), NuArquivo = nuArquivo.Trim(), msg });

        return new { nuRemessa, nuArquivo, statusPortal = "Rejeitado", mensagemStatus = msg };
    }

    public async Task<object> LiberarEnvioAsync(string nuRemessa, string nuArquivo, string operador, CancellationToken ct)
    {
        await using var cn = Open();
        var row = await ObterRemessaRowAsync(cn, nuRemessa, nuArquivo);
        if (row is null) throw new KeyNotFoundException("Remessa/arquivo nao encontrado.");

        var st = row.StatusPortal.Trim();
        if (st is "Enviado" or "Finalizado")
            throw new InvalidOperationException("Remessa ja encerrada.");
        if (st is not "Aprovado" and not "LiberadoEnvio")
            throw new InvalidOperationException("Libere envio somente apos aprovacao (status Aprovado).");
        if (st == "LiberadoEnvio" && !string.IsNullOrWhiteSpace(row.HashEntrada101))
            throw new InvalidOperationException("Envio ja liberado e arquivo ja copiado para ENTRADA_NOTIFICACAO.");

        if (row.QtdErro > 0)
            throw new InvalidOperationException("Existem registros em Erros — corrija e reprocesse antes de liberar.");
        if (row.QtdEmail <= 0)
            throw new InvalidOperationException("Nao ha registros de e-mail para envio (QtdEmail=0).");

        var emailEnvio = await EnsureEmailArquivoMetadataAsync(cn, row);
        var readablePath = HapvidaArquivoTxtMetadata.ResolveReadablePath(emailEnvio.CaminhoReferencia);
        if (string.IsNullOrWhiteSpace(readablePath))
            readablePath = HapvidaArquivoTxtMetadata.ResolveReadablePath(emailEnvio.Caminho);

        if (ShouldDeferCopyEntrada101ToSrv115(readablePath))
        {
            var msgPend = $"Liberado por {operador}. Copia Email (Downloads Notificacao) -> ENTRADA pendente no HapvidaNotificacaoConsole ({emailEnvio.Nome}).";
            await cn.ExecuteAsync(@"
UPDATE dbo.Notificacao_Remessa_Aprovacao
   SET StatusPortal = 'LiberadoEnvio',
       DtLiberacaoEnvio = COALESCE(DtLiberacaoEnvio, SYSUTCDATETIME()),
       MensagemStatus = @msg
 WHERE NuRemessa = @NuRemessa AND NuArquivo = @NuArquivo",
                new
                {
                    NuRemessa = nuRemessa.Trim(),
                    NuArquivo = nuArquivo.Trim(),
                    msg = msgPend
                });

            return new
            {
                nuRemessa,
                nuArquivo,
                statusPortal = "LiberadoEnvio",
                pendingCopyOnSrv115 = true,
                pendingCopyOn101 = true,
                emailFileName = emailEnvio.Nome,
                entrada101 = (object?)null
            };
        }

        var copy = await NotificacaoRemessaEntrada101Copier.CopyEmailToEntrada101Async(
            _cfg, cn, row, readablePath!, emailEnvio.Nome, ct);

        var msg = copy.CopiedNow
            ? $"Liberado por {operador}. Copiado para ENTRADA (101): {copy.FileName} ({copy.ByteLength:N0} bytes, SHA256 verificado)."
            : $"Liberado por {operador}. ENTRADA ja continha o mesmo arquivo (idempotente): {copy.FileName}.";

        await cn.ExecuteAsync(@"
UPDATE dbo.Notificacao_Remessa_Aprovacao
   SET StatusPortal = 'LiberadoEnvio',
       DtLiberacaoEnvio = COALESCE(DtLiberacaoEnvio, SYSUTCDATETIME()),
       CaminhoEntrada101 = @dest,
       HashEntrada101 = @hash,
       DtCopiaEntrada101 = SYSUTCDATETIME(),
       MensagemStatus = @msg
 WHERE NuRemessa = @NuRemessa AND NuArquivo = @NuArquivo",
            new
            {
                NuRemessa = nuRemessa.Trim(),
                NuArquivo = nuArquivo.Trim(),
                dest = copy.DestPath,
                hash = copy.Sha256Hex,
                msg
            });

        return new
        {
            nuRemessa,
            nuArquivo,
            statusPortal = "LiberadoEnvio",
                pendingCopyOnSrv115 = false,
                pendingCopyOn101 = false,
            entrada101 = new
            {
                copy.SourcePath,
                copy.DestPath,
                copy.FileName,
                copy.ByteLength,
                copy.Sha256Hex,
                copy.CopiedNow,
                copy.Verified
            }
        };
    }

    public async Task<object> ReprocessarSplitAsync(string nuRemessa, string nuArquivo, string operador, CancellationToken ct)
    {
        await using var cn = Open();
        var row = await ObterRemessaRowAsync(cn, nuRemessa, nuArquivo);
        if (row is null) throw new KeyNotFoundException("Remessa/arquivo nao encontrado.");

        if (StatusEncerrado(row.StatusPortal) || row.StatusPortal.Trim() == "LiberadoEnvio")
            throw new InvalidOperationException("Nao e possivel reprocessar remessa liberada ou encerrada.");

        var pipelineBase = row.CaminhoPipelineBase?.Trim();
        if (string.IsNullOrWhiteSpace(pipelineBase))
            throw new InvalidOperationException("CaminhoPipelineBase ausente no registro.");

        var diaPasta = Path.GetFileName(pipelineBase.TrimEnd('\\', '/'));
        var raiz = Path.GetFullPath(Path.Combine(pipelineBase, "..", "..", ".."));

        var caminhoOriginal = HapvidaArquivoTxtMetadata.ResolveReadablePath(
            Path.Combine(pipelineBase, row.NomeOriginal));
        if (string.IsNullOrWhiteSpace(caminhoOriginal))
        {
            var caminhoRecebido = HapvidaArquivoTxtMetadata.ResolveReadablePath(row.CaminhoRecebido);
            if (!string.IsNullOrWhiteSpace(caminhoRecebido))
                caminhoOriginal = caminhoRecebido;
        }

        if (string.IsNullOrWhiteSpace(caminhoOriginal))
        {
            var msgPend = $"Reprocess split solicitado por {operador}. Pendente no ProcessoMonitoraApiArquivos (101) — {row.NomeOriginal}.";
            await cn.ExecuteAsync(@"
UPDATE dbo.Notificacao_Remessa_Aprovacao
   SET ReprocessSplitPendente = 1,
       DtReprocessSplitSolicitado = SYSUTCDATETIME(),
       ReprocessSplitOperador = @operador,
       MensagemStatus = @msg
 WHERE NuRemessa = @NuRemessa AND NuArquivo = @NuArquivo",
                new
                {
                    NuRemessa = nuRemessa.Trim(),
                    NuArquivo = nuArquivo.Trim(),
                    operador,
                    msg = msgPend
                });

            return new
            {
                nuRemessa,
                nuArquivo,
                pendingReprocessOn115 = true,
                nomeOriginal = row.NomeOriginal,
                mensagemStatus = msgPend
            };
        }

        string? caminhoZip = null;
        var zipRow = await cn.QueryFirstOrDefaultAsync<string?>(@"
SELECT CaminhoArquivo FROM dbo.Notificacao_Remessa_Arquivo
 WHERE RemessaId = @Id AND TipoSaida = 'Zip'",
            new { row.Id });
        if (!string.IsNullOrWhiteSpace(zipRow))
            caminhoZip = HapvidaArquivoTxtMetadata.ResolveReadablePath(zipRow);

        NotificacaoSplitResult split;
        try
        {
            split = NotificacaoSplitService.Processar(
                caminhoOriginal, raiz, row.TipoArquivo, caminhoZip, diaPasta);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Split falhou: " + ex.Message, ex);
        }

        await using var tx = cn.BeginTransaction();
        await cn.ExecuteAsync(@"
UPDATE dbo.Notificacao_Remessa_Aprovacao
   SET QtdTotal = @QtdTotal,
       QtdEmail = @QtdEmail,
       QtdImpresso = @QtdImpresso,
       QtdErro = @QtdErro,
       ReprocessSplitPendente = 0,
       MensagemStatus = @msg
 WHERE Id = @Id",
            new
            {
                row.Id,
                split.QtdTotal,
                split.QtdEmail,
                split.QtdImpresso,
                split.QtdErro,
                msg = split.QtdErro > 0
                    ? $"Reprocessado por {operador}: {split.QtdErro} registro(s) em Erros."
                    : $"Reprocessado por {operador}."
            }, tx);

        await UpsertArquivoAsync(cn, tx, row.Id, "Recebido", row.NomeOriginal, split.CaminhoRecebido, split.QtdTotal);
        if (!string.IsNullOrEmpty(split.CaminhoZip))
            await UpsertArquivoAsync(cn, tx, row.Id, "Zip", Path.GetFileName(split.CaminhoZip), split.CaminhoZip, 1);
        if (!string.IsNullOrEmpty(split.CaminhoEmail))
            await UpsertArquivoAsync(cn, tx, row.Id, "Email", Path.GetFileName(split.CaminhoEmail), split.CaminhoEmail, split.QtdEmail);
        if (!string.IsNullOrEmpty(split.CaminhoImpresso))
            await UpsertArquivoAsync(cn, tx, row.Id, "Impresso", Path.GetFileName(split.CaminhoImpresso), split.CaminhoImpresso, split.QtdImpresso);
        if (!string.IsNullOrEmpty(split.CaminhoErro))
            await UpsertArquivoAsync(cn, tx, row.Id, "Erro", Path.GetFileName(split.CaminhoErro), split.CaminhoErro, split.QtdErro);

        tx.Commit();

        return new
        {
            nuRemessa,
            nuArquivo,
            qtdTotal = split.QtdTotal,
            qtdEmail = split.QtdEmail,
            qtdImpresso = split.QtdImpresso,
            qtdErro = split.QtdErro
        };
    }

    /// <summary>Envio operacional usa somente <c>Email\*_EMAIL.TXT</c>; impresso e informativo.</summary>
    private static async Task<(string Nome, string Caminho, string CaminhoReferencia)> EnsureEmailArquivoMetadataAsync(
        SqlConnection cn,
        NotificacaoRemessaListRow row)
    {
        var emailRow = await cn.QueryFirstOrDefaultAsync<(string NomeArquivo, string? CaminhoArquivo)>(@"
SELECT NomeArquivo, CaminhoArquivo
  FROM dbo.Notificacao_Remessa_Arquivo
 WHERE RemessaId = @Id AND TipoSaida = 'Email'",
            new { row.Id });

        var nome = emailRow.NomeArquivo?.Trim();
        if (string.IsNullOrWhiteSpace(nome) || !nome.Contains("_EMAIL", StringComparison.OrdinalIgnoreCase))
            nome = BuildEmailFileName(row.NomeOriginal);

        var caminhoDb = emailRow.CaminhoArquivo?.Trim();
        var pipeline = row.CaminhoPipelineBase?.Trim().TrimEnd('\\', '/');
        var caminhoRef = !string.IsNullOrWhiteSpace(caminhoDb)
            ? caminhoDb
            : !string.IsNullOrWhiteSpace(pipeline)
                ? Path.Combine(pipeline, "Email", nome)
                : "";

        if (string.IsNullOrWhiteSpace(caminhoRef))
            throw new InvalidOperationException(
                "Arquivo de e-mail nao registrado. Esperado registro Email no split (pasta Email, *_EMAIL.TXT).");

        var resolvido = HapvidaArquivoTxtMetadata.ResolveReadablePath(caminhoDb);
        if (string.IsNullOrWhiteSpace(resolvido) && !string.IsNullOrWhiteSpace(pipeline))
            resolvido = HapvidaArquivoTxtMetadata.ResolveReadablePath(Path.Combine(pipeline, "Email", nome));

        return (nome, resolvido ?? caminhoRef, caminhoRef);
    }

    private bool ShouldDeferCopyEntrada101ToSrv115(string? readableLocalPath)
    {
        var opt = _cfg.GetSection(NotificacaoRemessaEntrada101Options.SectionName)
            .Get<NotificacaoRemessaEntrada101Options>() ?? new NotificacaoRemessaEntrada101Options();
        var mode = (opt.CopyEntrada101Executor ?? "Auto").Trim();
        if (mode.Equals("Srv115", StringComparison.OrdinalIgnoreCase))
            return true;
        if (mode.Equals("Api", StringComparison.OrdinalIgnoreCase))
            return false;
        return string.IsNullOrWhiteSpace(readableLocalPath);
    }

    private static string BuildEmailFileName(string nomeOriginal)
    {
        var file = Path.GetFileName(nomeOriginal.Trim());
        var ext = Path.GetExtension(file);
        if (string.IsNullOrEmpty(ext))
            ext = ".TXT";
        var baseName = Path.GetFileNameWithoutExtension(file);
        return baseName + "_EMAIL" + ext;
    }

    private static bool StatusEncerrado(string? statusPortal)
    {
        var st = (statusPortal ?? "").Trim();
        return st is "Enviado" or "Finalizado";
    }

    private static async Task<NotificacaoRemessaListRow?> ObterRemessaRowAsync(SqlConnection cn, string nuRemessa, string nuArquivo)
    {
        return await cn.QueryFirstOrDefaultAsync<NotificacaoRemessaListRow>(@"
SELECT Id, NuRemessa, NuArquivo, CodEmpresa, TipoArquivo, NomeOriginal,
       CaminhoRecebido, CaminhoPipelineBase, StatusPortal,
       QtdTotal, QtdEmail, QtdImpresso, QtdErro,
       DtDownload, DtAprovacao, DtLiberacaoEnvio, MensagemStatus,
       CaminhoEntrada101, HashEntrada101, DtCopiaEntrada101
  FROM dbo.Notificacao_Remessa_Aprovacao
 WHERE NuRemessa = @NuRemessa AND NuArquivo = @NuArquivo",
            new { NuRemessa = nuRemessa.Trim(), NuArquivo = nuArquivo.Trim() });
    }

    private static async Task UpsertArquivoAsync(
        SqlConnection cn,
        SqlTransaction tx,
        long remessaId,
        string tipoSaida,
        string nomeArquivo,
        string? caminho,
        int qtdRegistros)
    {
        await cn.ExecuteAsync(@"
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

    private SqlConnection Open()
    {
        var cs = _cfg.GetConnectionString("DefaultConnection")
                 ?? throw new InvalidOperationException("DefaultConnection ausente.");
        return new SqlConnection(cs);
    }

    private static string? NormalizeTipo(string? tipo)
    {
        if (string.IsNullOrWhiteSpace(tipo)) return null;
        var t = tipo.Trim().ToUpperInvariant();
        return t is "PF" or "PJ" or "PME" ? t : null;
    }
}

internal sealed class NotificacaoRemessaListRow
{
    public long Id { get; set; }
    public string NuRemessa { get; set; } = "";
    public string NuArquivo { get; set; } = "";
    public string? CodEmpresa { get; set; }
    public string TipoArquivo { get; set; } = "";
    public string NomeOriginal { get; set; } = "";
    public string? CaminhoRecebido { get; set; }
    public string? CaminhoPipelineBase { get; set; }
    public string StatusPortal { get; set; } = "";
    public int QtdTotal { get; set; }
    public int QtdEmail { get; set; }
    public int QtdImpresso { get; set; }
    public int QtdErro { get; set; }
    public DateTime DtDownload { get; set; }
    public DateTime? DtAprovacao { get; set; }
    public DateTime? DtLiberacaoEnvio { get; set; }
    public string? MensagemStatus { get; set; }
    public string? CaminhoEntrada101 { get; set; }
    public string? HashEntrada101 { get; set; }
    public DateTime? DtCopiaEntrada101 { get; set; }
    public bool ReprocessSplitPendente { get; set; }
    public DateTime? DtReprocessSplitSolicitado { get; set; }
}

internal sealed class NotificacaoRemessaArquivoRow
{
    public long Id { get; set; }
    public string TipoSaida { get; set; } = "";
    public string NomeArquivo { get; set; } = "";
    public string? CaminhoArquivo { get; set; }
    public int QtdRegistros { get; set; }
    public DateTime DtCriacao { get; set; }
}
