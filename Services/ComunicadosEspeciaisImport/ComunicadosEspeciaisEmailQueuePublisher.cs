using System.Globalization;
using System.Security.Cryptography;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Data.SqlClient;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

public sealed class ComunicadosEspeciaisEmailQueuePublisher
{
    private readonly string _storageConnectionString;
    private readonly string _containerName;
    private readonly string _destPrefix;
    private readonly string _sqlConnectionString;
    private readonly string _sqlTable;

    public ComunicadosEspeciaisEmailQueuePublisher(IConfiguration configuration)
    {
        var importSection = configuration.GetSection("ComunicadosEspeciaisImport");
        var storageSection = configuration.GetSection("AzureStorage");

        _storageConnectionString = ResolveStorageConnectionString(configuration, storageSection);
        _containerName = First(
            storageSection["Container"],
            Environment.GetEnvironmentVariable("BLOB_CONTAINER")) ?? "repositorio";
        _destPrefix = EnsureSlash(First(
            importSection["QueueDestPrefix"],
            storageSection["DestPrefix"],
            Environment.GetEnvironmentVariable("DEST_PREFIX")) ?? "FILA/");
        _sqlConnectionString = configuration.GetConnectionString("DefaultConnection") ?? "";
        _sqlTable = First(
            importSection["QueueSqlTable"],
            storageSection["SqlTable"],
            Environment.GetEnvironmentVariable("SQL_TABLE")) ?? "Email_Comunicado";

        IsConfigured = !string.IsNullOrWhiteSpace(_storageConnectionString)
            && !string.IsNullOrWhiteSpace(_sqlConnectionString);
    }

    public bool IsConfigured { get; }

    public string QueueBlobPathFor(string codigo)
        => QueueBlobPathFor(codigo, CurrentDateKey());

    public string QueueBlobPathFor(string codigo, string dateKey)
        => $"{_destPrefix}C/{dateKey}/{codigo}.JSON";

    private static string CurrentDateKey()
        => DateTimeOffset.Now.ToOffset(TimeSpan.FromHours(-3)).ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    public async Task<string> PublishAsync(
        byte[] sendGridJsonBytes,
        string codigo,
        CancellationToken ct)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("Configure AzureStorage:ConnectionString para liberar envio.");
        if (IsDevelopmentStorage(_storageConnectionString))
            throw new InvalidOperationException(
                "AzureStorage:ConnectionString aponta para emulador local (127.0.0.1:10000). " +
                "Use a connection string da conta globalf/repositorio ou AzureFiles:ConnectionString.");
        var dateKey = CurrentDateKey();
        var blobName = QueueBlobPathFor(codigo, dateKey);

        var container = new BlobContainerClient(_storageConnectionString, _containerName);
        await container.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: ct);

        var blob = container.GetBlobClient(blobName);
        try
        {
            await using var stream = new MemoryStream(sendGridJsonBytes, writable: false);
            await blob.UploadAsync(stream, new BlobUploadOptions
            {
                HttpHeaders = new BlobHttpHeaders { ContentType = "application/json" },
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All }
            }, ct);
        }
        catch (RequestFailedException ex) when (ex.Status is 409 or 412)
        {
            // blob ja existe
        }

        await UpsertPendingAsync(dateKey, blobName, 'C', codigo, SHA256.HashData(sendGridJsonBytes), ct);
        return blobName;
    }

    private async Task UpsertPendingAsync(
        string dateKey,
        string filePath,
        char tipo,
        string xId,
        byte[] hash,
        CancellationToken ct)
    {
        try
        {
            await using var conn = new SqlConnection(_sqlConnectionString);
            await conn.OpenAsync(ct);

            var insertSql = $"""
INSERT INTO dbo.{_sqlTable} (DateKey, FilePath, Tipo, Status, X_Id_Message, ContentHash)
VALUES (@dateKey, @filePath, @tipo, 'Pending', @xId, @hash);
""";

            await using var cmd = new SqlCommand(insertSql, conn);
            cmd.CommandTimeout = 90;
            cmd.Parameters.AddWithValue("@dateKey", dateKey);
            cmd.Parameters.AddWithValue("@filePath", filePath);
            cmd.Parameters.AddWithValue("@tipo", tipo);
            cmd.Parameters.AddWithValue("@xId", xId);
            cmd.Parameters.AddWithValue("@hash", hash);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (SqlException ex) when (ex.Number is 2627 or 2601)
        {
            await using var conn = new SqlConnection(_sqlConnectionString);
            await conn.OpenAsync(ct);

            var updateSql = $"""
UPDATE dbo.{_sqlTable} WITH (ROWLOCK)
   SET Tipo = @tipo,
       X_Id_Message = COALESCE(@xId, X_Id_Message),
       ContentHash = COALESCE(@hash, ContentHash),
       Status = CASE WHEN Status IS NULL OR Status = '' THEN 'Pending' ELSE Status END
 WHERE FilePath = @filePath;
""";

            await using var cmd = new SqlCommand(updateSql, conn);
            cmd.CommandTimeout = 90;
            cmd.Parameters.AddWithValue("@filePath", filePath);
            cmd.Parameters.AddWithValue("@tipo", tipo);
            cmd.Parameters.AddWithValue("@xId", xId);
            cmd.Parameters.AddWithValue("@hash", hash);
            await cmd.ExecuteNonQueryAsync(ct);
        }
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

    private static string EnsureSlash(string value) =>
        string.IsNullOrWhiteSpace(value) ? "" : value.EndsWith('/') ? value : value + "/";

    private static string? First(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
}
