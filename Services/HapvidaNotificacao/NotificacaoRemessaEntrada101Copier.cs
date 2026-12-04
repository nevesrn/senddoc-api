using System.Security.Cryptography;
using Dapper;
using Microsoft.Data.SqlClient;
using SendDoc.Api.Services.HapvidaBoletos;

namespace SendDoc.Api.Services.HapvidaNotificacao;

internal sealed class NotificacaoRemessaEntrada101Options
{
    public const string SectionName = "HapvidaNotificacao";

    /// <summary>Pasta monitorada pelo HapvidaNotificacaoConsole (101).</summary>
    public string EntradaNotificacaoPath { get; set; } =
        @"\\192.168.18.101\c$\ENTRADA\ENVIOS_HAPVIDA\ENTRADA_NOTIFICACAO";

    /// <summary>Auto = copia na API so se o arquivo existir localmente; senao fila no console 101. Api = sempre API. Srv115 = sempre fila no monitor (legado).</summary>
    public string CopyEntrada101Executor { get; set; } = "Auto";
}

internal sealed record Entrada101CopyResult(
    string SourcePath,
    string DestPath,
    string FileName,
    string Sha256Hex,
    long ByteLength,
    bool CopiedNow,
    bool Verified);

internal static class NotificacaoRemessaEntrada101Copier
{
    public const string PipelineStatusRecebido = "Recebido";

    public static async Task<Entrada101CopyResult> CopyEmailToEntrada101Async(
        IConfiguration cfg,
        SqlConnection cn,
        NotificacaoRemessaListRow row,
        string sourcePath,
        string emailFileName,
        CancellationToken ct)
    {
        var opt = cfg.GetSection(NotificacaoRemessaEntrada101Options.SectionName)
            .Get<NotificacaoRemessaEntrada101Options>() ?? new NotificacaoRemessaEntrada101Options();
        var entradaRoot = (opt.EntradaNotificacaoPath ?? "").Trim();
        if (string.IsNullOrWhiteSpace(entradaRoot))
            throw new InvalidOperationException("HapvidaNotificacao:EntradaNotificacaoPath nao configurado.");

        entradaRoot = NormalizeDirectoryRoot(entradaRoot);
        Directory.CreateDirectory(entradaRoot);

        var nome = Path.GetFileName(emailFileName.Trim());
        if (!nome.Contains("_EMAIL", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Nome de e-mail invalido (esperado *_EMAIL.TXT).");

        var destPath = Path.Combine(entradaRoot, nome);
        var sourceBytes = await File.ReadAllBytesAsync(sourcePath, ct);
        if (sourceBytes.Length == 0)
            throw new InvalidOperationException("Arquivo de e-mail na origem esta vazio.");

        var sourceHash = ComputeSha256Hex(sourceBytes);

        if (!string.IsNullOrWhiteSpace(row.HashEntrada101)
            && string.Equals(row.HashEntrada101.Trim(), sourceHash, StringComparison.OrdinalIgnoreCase)
            && string.Equals(row.CaminhoEntrada101?.Trim(), destPath, StringComparison.OrdinalIgnoreCase)
            && File.Exists(destPath))
        {
            var destHash = await ComputeSha256HexFromFileAsync(destPath, ct);
            if (string.Equals(destHash, sourceHash, StringComparison.OrdinalIgnoreCase))
            {
                await UpsertPipelineRecebidoAsync(cn, nome, row.QtdEmail, ct);
                return new Entrada101CopyResult(sourcePath, destPath, nome, sourceHash, sourceBytes.Length, false, true);
            }
        }

        if (File.Exists(destPath))
        {
            var existingHash = await ComputeSha256HexFromFileAsync(destPath, ct);
            if (string.Equals(existingHash, sourceHash, StringComparison.OrdinalIgnoreCase))
            {
                await UpsertPipelineRecebidoAsync(cn, nome, row.QtdEmail, ct);
                return new Entrada101CopyResult(sourcePath, destPath, nome, sourceHash, sourceBytes.Length, false, true);
            }

            throw new InvalidOperationException(
                $"Ja existe arquivo diferente em ENTRADA_NOTIFICACAO: {nome}. Remova ou renomeie antes de liberar.");
        }

        var tempPath = destPath + ".copying";
        try
        {
            await File.WriteAllBytesAsync(tempPath, sourceBytes, ct);
            var tempHash = await ComputeSha256HexFromFileAsync(tempPath, ct);
            if (!string.Equals(tempHash, sourceHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Falha de integridade apos gravar temporario na ENTRADA.");

            if (File.Exists(destPath))
                File.Delete(destPath);

            File.Move(tempPath, destPath);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* best effort */ }
            }
        }

        var finalHash = await ComputeSha256HexFromFileAsync(destPath, ct);
        if (!string.Equals(finalHash, sourceHash, StringComparison.OrdinalIgnoreCase)
            || new FileInfo(destPath).Length != sourceBytes.Length)
            throw new InvalidOperationException("Copia para ENTRADA_NOTIFICACAO falhou verificacao de integridade (SHA256/tamanho).");

        await UpsertPipelineRecebidoAsync(cn, nome, row.QtdEmail, ct);
        return new Entrada101CopyResult(sourcePath, destPath, nome, sourceHash, sourceBytes.Length, true, true);
    }

    public static async Task UpsertPipelineRecebidoAsync(
        SqlConnection cn,
        string arquivoNome,
        int qtdEmail,
        CancellationToken ct)
    {
        await cn.ExecuteAsync(new CommandDefinition(
            "dbo.UpsertNotificacao_Arquivo_Pipeline",
            new
            {
                Arquivo_Nome = arquivoNome,
                PipelineStatus = PipelineStatusRecebido,
                PipelineDetail = "Copiado na liberacao (Email -> ENTRADA_NOTIFICACAO)",
                QtdPrevista = qtdEmail > 0 ? qtdEmail : (int?)null,
                Arquivo_Id = (int?)null
            },
            commandType: System.Data.CommandType.StoredProcedure,
            cancellationToken: ct));
    }

    private static string ComputeSha256Hex(byte[] bytes)
    {
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash);
    }

    private static string NormalizeDirectoryRoot(string path)
    {
        path = path.Trim().TrimEnd('\\', '/');
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            return path;
        return Path.GetFullPath(path);
    }

    private static async Task<string> ComputeSha256HexFromFileAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash);
    }
}
