using Microsoft.Extensions.Logging;

namespace SendDoc.Api.Services;

/// <summary>
/// Durante a migracao File Share -&gt; Blob: tenta blob primeiro, depois File Share/mount local.
/// </summary>
public sealed class CompositeCertificateStorageService : IAzureBlobService
{
    private readonly AzureBlobService _blob;
    private readonly AzureFileShareService _fileShare;
    private readonly ILogger<CompositeCertificateStorageService> _logger;

    public CompositeCertificateStorageService(
        AzureBlobService blob,
        AzureFileShareService fileShare,
        ILogger<CompositeCertificateStorageService> logger)
    {
        _blob = blob;
        _fileShare = fileShare;
        _logger = logger;
    }

    public async Task<Stream?> TryDownloadAsync(string blobName, CancellationToken ct)
    {
        Exception? blobError = null;
        try
        {
            var fromBlob = await _blob.TryDownloadAsync(blobName, ct);
            if (fromBlob is not null)
                return fromBlob;
        }
        catch (Exception ex)
        {
            blobError = ex;
            _logger.LogWarning(ex, "Blob download falhou; tentando File Share: '{Path}'", blobName);
        }

        try
        {
            var fromShare = await _fileShare.TryDownloadAsync(blobName, ct);
            if (fromShare is not null)
            {
                _logger.LogInformation("Storage fallback FileShare HIT: '{Path}'", blobName);
                return fromShare;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "File Share download falhou: '{Path}'", blobName);
            throw blobError ?? ex;
        }

        if (blobError is not null)
            throw blobError;

        return null;
    }

    public Task UploadAsync(string blobName, byte[] bytes, CancellationToken ct) =>
        _blob.UploadAsync(blobName, bytes, ct);

    public async Task DeleteIfExistsAsync(string blobName, CancellationToken ct)
    {
        await _blob.DeleteIfExistsAsync(blobName, ct);
        await _fileShare.DeleteIfExistsAsync(blobName, ct);
    }

    public async Task<bool> ExistsAsync(string blobName, CancellationToken ct)
    {
        if (await _blob.ExistsAsync(blobName, ct))
            return true;

        return await _fileShare.ExistsAsync(blobName, ct);
    }
}
