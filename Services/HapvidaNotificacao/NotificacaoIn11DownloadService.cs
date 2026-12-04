using Dapper;
using Microsoft.Data.SqlClient;

namespace SendDoc.Api.Services.HapvidaNotificacao;

public sealed class NotificacaoIn11DownloadResult
{
    public required byte[] Content { get; init; }
    public required string FileName { get; init; }
    public required string In11BlobPath { get; init; }
    public required int SelectedCount { get; init; }
    public required int WrittenCount { get; init; }
    public required int MissingCount { get; init; }
    public required IReadOnlyList<string> WrittenXIds { get; init; }
    public required bool ServedFromCache { get; init; }
    public long BatchId { get; init; }
}

public sealed class NotificacaoIn11DownloadService
{
    private const int MaxParallelBlobReads = 12;

    private readonly IConfiguration _cfg;
    private readonly IAzureBlobService _fileSvc;

    public NotificacaoIn11DownloadService(IConfiguration cfg, IAzureBlobService fileSvc)
    {
        _cfg = cfg;
        _fileSvc = fileSvc;
    }

    public async Task<NotificacaoIn11DownloadResult?> DownloadAsync(
        int arquivoId,
        bool regenerate,
        CancellationToken ct)
    {
        await using var cn = Open();
        var batch = await cn.QueryFirstOrDefaultAsync<BatchRow>(@"
SELECT TOP 1 b.BatchId, b.Arquivo_Nome, b.Status, b.In11FilePath
FROM dbo.Notificacao_Resend_Batch b WITH (NOLOCK)
WHERE b.Arquivo_Id = @arquivoId
ORDER BY b.BatchId DESC;",
            new { arquivoId });

        if (batch is null)
            return null;

        var batchStatus = batch.Status ?? "";
        if (!string.Equals(batchStatus, "In11Ready", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(batchStatus, "In11Generated", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("IN11 ainda nao esta liberado para este arquivo.");

        var arquivoNome = batch.Arquivo_Nome ?? "";
        var folderName = CertificateStoragePaths.ExtractOriginalNotificationFolderName(arquivoNome);
        if (string.IsNullOrWhiteSpace(folderName))
            throw new InvalidOperationException("Nome da pasta IN11 nao identificado para este arquivo.");

        var fileName = $"{folderName.Trim()}_IN11.TXT";
        var in11Path = NormalizeIn11Path(batch.In11FilePath, folderName, fileName);

        if (!regenerate &&
            string.Equals(batchStatus, "In11Generated", StringComparison.OrdinalIgnoreCase) &&
            await _fileSvc.ExistsAsync(in11Path, ct))
        {
            await using var cached = await _fileSvc.TryDownloadAsync(in11Path, ct)
                ?? throw new InvalidOperationException("IN11 agregado indisponivel no storage.");
            using var ms = new MemoryStream();
            await cached.CopyToAsync(ms, ct);
            return new NotificacaoIn11DownloadResult
            {
                Content = ms.ToArray(),
                FileName = fileName,
                In11BlobPath = in11Path,
                SelectedCount = 0,
                WrittenCount = 0,
                MissingCount = 0,
                WrittenXIds = Array.Empty<string>(),
                ServedFromCache = true,
                BatchId = batch.BatchId
            };
        }

        var rows = (await cn.QueryAsync<string>(EligibleXIdsSql, new { batchId = batch.BatchId, arquivoId }, commandTimeout: 120)).ToList();
        if (rows.Count == 0)
            throw new InvalidOperationException("Nao ha notificacoes processadas ou em insucesso para gerar IN11.");

        var (content, writtenXIds, missingCount) = await BuildAggregateAsync(folderName, rows, ct);

        if (content.Length == 0)
            throw new InvalidOperationException("Nenhum arquivo TXT do IN11 foi encontrado no storage.");

        await _fileSvc.UploadAsync(in11Path, content, ct);

        await cn.ExecuteAsync(@"
UPDATE dbo.Notificacao_Resend_Batch
   SET Status = 'In11Generated',
       In11FilePath = @in11Path,
       UpdatedAt = SYSUTCDATETIME()
 WHERE BatchId = @batchId;",
            new { batchId = batch.BatchId, in11Path });

        return new NotificacaoIn11DownloadResult
        {
            Content = content,
            FileName = fileName,
            In11BlobPath = in11Path,
            SelectedCount = rows.Count,
            WrittenCount = writtenXIds.Count,
            MissingCount = missingCount,
            WrittenXIds = writtenXIds,
            ServedFromCache = false,
            BatchId = batch.BatchId
        };
    }

    public static string NormalizeIn11Path(string? stored, string folderName, string fileName)
    {
        if (!string.IsNullOrWhiteSpace(stored))
            return stored.Trim();
        return $"/IN11/{folderName}/{fileName}";
    }

    private async Task<(byte[] Content, List<string> WrittenXIds, int MissingCount)> BuildAggregateAsync(
        string folderName,
        IReadOnlyList<string> rows,
        CancellationToken ct)
    {
        var slots = new byte[]?[rows.Count];
        var xIds = new string[rows.Count];
        var missing = 0;

        await Parallel.ForEachAsync(
            Enumerable.Range(0, rows.Count),
            new ParallelOptions { MaxDegreeOfParallelism = MaxParallelBlobReads, CancellationToken = ct },
            async (index, token) =>
            {
                var xId = (rows[index] ?? "").Trim();
                xIds[index] = xId;
                if (string.IsNullOrWhiteSpace(xId))
                    return;

                var path = $"/IN11/{folderName}/{xId}.TXT";
                await using var input = await _fileSvc.TryDownloadAsync(path, token);
                if (input is null)
                {
                    Interlocked.Increment(ref missing);
                    return;
                }

                await using var normalized = new MemoryStream();
                await input.CopyToAsync(normalized, token);
                var bytes = normalized.ToArray();
                var length = bytes.Length;
                while (length > 0 && (bytes[length - 1] == (byte)'\r' || bytes[length - 1] == (byte)'\n'))
                    length--;

                if (length == 0)
                    return;

                if (length == bytes.Length)
                    slots[index] = bytes;
                else
                    slots[index] = bytes.AsMemory(0, length).ToArray();
            });

        using var output = new MemoryStream();
        var writtenXIds = new List<string>();
        var wroteAny = false;
        for (var i = 0; i < rows.Count; i++)
        {
            var chunk = slots[i];
            if (chunk is null || chunk.Length == 0)
                continue;

            if (wroteAny)
            {
                output.WriteByte((byte)'\r');
                output.WriteByte((byte)'\n');
            }

            output.Write(chunk, 0, chunk.Length);
            wroteAny = true;
            if (!string.IsNullOrWhiteSpace(xIds[i]))
                writtenXIds.Add(xIds[i]);
        }

        return (output.ToArray(), writtenXIds, missing);
    }

    private SqlConnection Open()
    {
        var cs = _cfg.GetConnectionString("DefaultConnection")
                 ?? throw new InvalidOperationException("DefaultConnection ausente.");
        return new SqlConnection(cs);
    }

    private const string EligibleXIdsSql = """
SELECT DISTINCT src.X_Id_Message
FROM (
    SELECT e.X_Id_Message
    FROM dbo.Emails e WITH (NOLOCK)
    WHERE e.Arquivo_id = @arquivoId
      AND (
            NULLIF(LTRIM(RTRIM(e.Produto)), '') = 'Notificacao'
         OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'N'
      )
      AND (e.StatusEnvio = 11 OR e.StatusEnvio BETWEEN 21 AND 29)

    UNION

    SELECT i.X_Id_Message
    FROM dbo.Notificacao_Resend_Item i WITH (NOLOCK)
    LEFT JOIN dbo.Emails e WITH (NOLOCK) ON e.X_Id_Message = i.X_Id_Message AND e.dtVencimento = i.dtVencimento
    WHERE i.BatchId = @batchId
      AND (
            (i.Status = 'Queued' AND (COALESCE(i.FinalStatus, e.StatusEnvio, i.StatusCurrent) = 11 OR COALESCE(i.FinalStatus, e.StatusEnvio, i.StatusCurrent) BETWEEN 21 AND 29))
         OR (i.Status = 'Skipped' AND (i.StatusOriginal = 11 OR i.StatusOriginal BETWEEN 21 AND 29))
         OR (i.Status NOT IN ('Queued', 'Skipped') AND (COALESCE(i.FinalStatus, e.StatusEnvio, i.StatusCurrent, i.StatusOriginal) = 11 OR COALESCE(i.FinalStatus, e.StatusEnvio, i.StatusCurrent, i.StatusOriginal) BETWEEN 21 AND 29))
      )
) src
ORDER BY src.X_Id_Message;
""";

    private sealed class BatchRow
    {
        public long BatchId { get; init; }
        public string? Arquivo_Nome { get; init; }
        public string? Status { get; init; }
        public string? In11FilePath { get; init; }
    }
}
