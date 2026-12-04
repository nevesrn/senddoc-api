using System.Text.Json;
using Azure.Storage.Blobs;
using Dapper;
using Microsoft.Data.SqlClient;
using SendDoc.Api.Services.ComunicadosEspeciaisSequence;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

public sealed record ComunicadosEspeciaisStampProgress(long LoteId, int Total, int PendingStamp, int Completed);

public sealed record PendingStampRegistroRow(
    long RegistroId,
    long LoteId,
    string Codigo,
    string Tipo,
    byte CurrentContactStep,
    string? Email,
    string? Email2,
    string? Email3,
    string? Whatsapp1,
    string? Whatsapp2);

public sealed class ComunicadosEspeciaisStampRowProcessor
{
    private readonly string _storageConnectionString;
    private readonly string _containerName;
    private readonly string _sqlConnectionString;
    private readonly string _joinBlobPrefix;
    private readonly string _stampBlobPrefix;
    private readonly ComunicadosEspeciaisSerproStamper _stamper;
    private readonly ComunicadosEspeciaisEmailQueuePublisher _queuePublisher;

    public ComunicadosEspeciaisStampRowProcessor(
        IConfiguration configuration,
        ComunicadosEspeciaisSerproStamper stamper,
        ComunicadosEspeciaisEmailQueuePublisher queuePublisher)
    {
        _stamper = stamper;
        _queuePublisher = queuePublisher;

        var importSection = configuration.GetSection("ComunicadosEspeciaisImport");
        var storageSection = configuration.GetSection("AzureStorage");

        _storageConnectionString = ResolveStorageConnectionString(configuration, storageSection);
        _containerName = First(
            storageSection["Container"],
            Environment.GetEnvironmentVariable("BLOB_CONTAINER")) ?? "repositorio";
        _sqlConnectionString = configuration.GetConnectionString("DefaultConnection") ?? "";
        _joinBlobPrefix = importSection["JoinBlobPrefix"]?.Trim().Trim('/') ?? "COMUNICADOS";
        _stampBlobPrefix = importSection["StampBlobPrefix"]?.Trim().Trim('/')
            ?? "COMUNICADOS/IMPORT/STAMP";
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_storageConnectionString)
        && !string.IsNullOrWhiteSpace(_sqlConnectionString)
        && _stamper.IsConfigured
        && _queuePublisher.IsConfigured;

    public static async Task<ComunicadosEspeciaisStampProgress?> GetProgressAsync(
        IConfiguration configuration,
        long loteId,
        CancellationToken ct)
    {
        var connectionString = configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
            return null;

        await using var cn = new SqlConnection(connectionString);
        var row = await cn.QueryFirstOrDefaultAsync<(int Total, int PendingStamp)>(new CommandDefinition(@"
SELECT
    COUNT(*) AS Total,
    SUM(CASE WHEN Status = 'PendingStamp' THEN 1 ELSE 0 END) AS PendingStamp
FROM dbo.ComunicadoEspecial_Registro WITH (NOLOCK)
WHERE LoteId = @LoteId;",
            new { LoteId = loteId },
            cancellationToken: ct));

        if (row.Total == 0)
            return null;

        return new ComunicadosEspeciaisStampProgress(
            loteId,
            row.Total,
            row.PendingStamp,
            row.Total - row.PendingStamp);
    }

    public async Task<bool> TryFinalizeRegistroAsync(PendingStampRegistroRow row, CancellationToken ct)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("ComunicadoStampWorker nao configurado (storage, SQL, Serpro ou fila e-mail).");

        var stampBlobPath = ComunicadosEspeciaisStampPaths.PreStampBlobPath(row.LoteId, row.Codigo, _stampBlobPrefix);
        var notificationJson = await DownloadTextAsync(stampBlobPath, ct);
        if (string.IsNullOrWhiteSpace(notificationJson))
            throw new InvalidOperationException($"Payload pre-carimbo ausente: {stampBlobPath}");

        var stamped = await _stamper.StampAsync(notificationJson, ct);
        var stampedBytes = ComunicadosEspeciaisSendGridJsonBuilder.ToUtf8Bytes(stamped.UpdatedJson);

        var email1 = ComunicadoEspecialContactSequence.NormalizeEmail(row.Email);
        var queueEmail = ComunicadoEspecialContactSequence.IsEmailStep(row.CurrentContactStep);

        string? queueBlobPath = null;
        if (queueEmail)
            queueBlobPath = await _queuePublisher.PublishAsync(stampedBytes, row.Codigo, ct);

        var joinJson = ComunicadosEspeciaisSendGridJsonBuilder.BuildJoinJson(
            row.Codigo,
            row.Tipo,
            stamped.UpdatedJson,
            stamped.StampJson);
        var joinPath = $"{_joinBlobPrefix}/{row.Codigo}.json";
        await UploadBytesAsync(joinPath, ComunicadosEspeciaisSendGridJsonBuilder.ToUtf8Bytes(joinJson), ct);

        var initialStatus = queueEmail
            ? "Pending"
            : ComunicadoEspecialContactSequence.StatusWhatsAppReady;

        await using var cn = new SqlConnection(_sqlConnectionString);
        await cn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);

        var updated = await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_Registro
   SET Status = @Status,
       Attempts = CASE WHEN @QueueEmail = 1 THEN 1 ELSE Attempts END,
       ContactSequenceStatus = @SequenceActive,
       UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId AND Status = @PendingStamp;",
            new
            {
                RegistroId = row.RegistroId,
                Status = initialStatus,
                QueueEmail = queueEmail ? 1 : 0,
                SequenceActive = ComunicadoEspecialContactSequence.SequenceActive,
                PendingStamp = ComunicadoEspecialContactSequence.StatusPendingStamp
            },
            transaction: tx,
            cancellationToken: ct));

        if (updated == 0)
        {
            await tx.RollbackAsync(ct);
            return false;
        }

        var rawJson = JsonSerializer.Serialize(new
        {
            tipo = row.Tipo,
            stampBlobPath,
            queueBlobPath,
            joinPath,
            queuedEmail = queueEmail,
            stampedAt = DateTime.UtcNow
        });

        await cn.ExecuteAsync(new CommandDefinition(@"
INSERT INTO dbo.ComunicadoEspecial_Evento (RegistroId, EventType, EventAt, ProviderId, RawJson)
VALUES (@RegistroId, 'generated', @EventAt, @ProviderId, @RawJson);",
            new
            {
                RegistroId = row.RegistroId,
                EventAt = DateTime.UtcNow,
                ProviderId = row.Codigo,
                RawJson = rawJson
            },
            transaction: tx,
            cancellationToken: ct));

        await tx.CommitAsync(ct);
        return true;
    }

    private async Task<string?> DownloadTextAsync(string blobPath, CancellationToken ct)
    {
        var container = new BlobContainerClient(_storageConnectionString, _containerName);
        var blob = container.GetBlobClient(blobPath);
        if (!await blob.ExistsAsync(ct))
            return null;

        var download = await blob.DownloadContentAsync(ct);
        return download.Value.Content.ToString();
    }

    private async Task UploadBytesAsync(string blobPath, byte[] bytes, CancellationToken ct)
    {
        var container = new BlobContainerClient(_storageConnectionString, _containerName);
        await container.CreateIfNotExistsAsync(cancellationToken: ct);
        var blob = container.GetBlobClient(blobPath);
        await using var stream = new MemoryStream(bytes, writable: false);
        await blob.UploadAsync(stream, overwrite: true, cancellationToken: ct);
    }

    private static string ResolveStorageConnectionString(IConfiguration configuration, IConfigurationSection storageSection)
    {
        var configured = First(
            storageSection["ConnectionString"],
            Environment.GetEnvironmentVariable("STORAGE_CONNECTION_STRING")) ?? "";

        if (!IsDevelopmentStorage(configured))
            return configured;

        var filesConn = configuration.GetSection("AzureFiles:ConnectionString").Value;
        if (!string.IsNullOrWhiteSpace(filesConn) && !IsDevelopmentStorage(filesConn))
            return filesConn;

        return configured;
    }

    private static bool IsDevelopmentStorage(string? connectionString) =>
        !string.IsNullOrWhiteSpace(connectionString)
        && connectionString.Contains("UseDevelopmentStorage", StringComparison.OrdinalIgnoreCase);

    private static string? First(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}
