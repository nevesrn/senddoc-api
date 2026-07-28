using Azure.Storage.Blobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace SendDoc.Api.Services
{
    public interface IAzureBlobService
    {
        Task<Stream?> TryDownloadAsync(string blobName, CancellationToken ct);
        Task UploadAsync(string blobName, byte[] bytes, CancellationToken ct);
        Task DeleteIfExistsAsync(string blobName, CancellationToken ct);
        Task<bool> ExistsAsync(string blobName, CancellationToken ct);
    }

    public sealed class AzureBlobAccessException : Exception
    {
        public AzureBlobAccessException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    public class AzureBlobService : IAzureBlobService
    {
        private readonly string _connectionString;
        private readonly string _container;
        private readonly string _basePath;
        private readonly ILogger<AzureBlobService> _logger;

        public AzureBlobService(IConfiguration configuration, ILogger<AzureBlobService> logger)
        {
            _connectionString = configuration.GetSection("AzureStorage:ConnectionString").Value ?? string.Empty;
            _container = configuration.GetSection("AzureStorage:Container").Value ?? "repositorio";
            _basePath = configuration.GetSection("AzureStorage:BasePath").Value ?? string.Empty;
            _logger = logger;
        }

        public async Task<Stream?> TryDownloadAsync(string blobName, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(_connectionString) || string.IsNullOrWhiteSpace(_container))
                return null;

            var path = BuildPath(blobName);

            try
            {
                var blob = GetBlobClient(path);
                if (!await blob.ExistsAsync(ct))
                {
                    _logger.LogInformation("AzureBlob MISS: container='{Container}', path='{Path}'", _container, path);
                    return null;
                }

                _logger.LogInformation("AzureBlob HIT: container='{Container}', path='{Path}'", _container, path);
                var mem = new MemoryStream();
                await blob.DownloadToAsync(mem, ct);
                mem.Position = 0;
                return mem;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AzureBlob download failed: container='{Container}', path='{Path}'", _container, path);
                throw new AzureBlobAccessException("Falha ao acessar o storage. Tente novamente mais tarde.", ex);
            }
        }

        public async Task UploadAsync(string blobName, byte[] bytes, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(_connectionString) || string.IsNullOrWhiteSpace(_container))
                throw new InvalidOperationException("Azure Storage nao configurado.");

            var path = BuildPath(blobName);
            try
            {
                var blob = GetBlobClient(path);
                using var mem = new MemoryStream(bytes);
                await blob.UploadAsync(mem, overwrite: true, cancellationToken: ct);
                _logger.LogInformation("AzureBlob UPLOAD: container='{Container}', path='{Path}', bytes={Bytes}", _container, path, bytes.Length);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AzureBlob upload failed: container='{Container}', path='{Path}'", _container, path);
                throw new AzureBlobAccessException("Falha ao gravar no storage. Tente novamente mais tarde.", ex);
            }
        }

        public async Task DeleteIfExistsAsync(string blobName, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(_connectionString) || string.IsNullOrWhiteSpace(_container))
                return;

            var path = BuildPath(blobName);
            try
            {
                var blob = GetBlobClient(path);
                await blob.DeleteIfExistsAsync(cancellationToken: ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AzureBlob delete failed: container='{Container}', path='{Path}'", _container, path);
                throw new AzureBlobAccessException("Falha ao excluir arquivo no storage.", ex);
            }
        }

        public async Task<bool> ExistsAsync(string blobName, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(_connectionString) || string.IsNullOrWhiteSpace(_container))
                return false;

            var path = BuildPath(blobName);
            try
            {
                return await GetBlobClient(path).ExistsAsync(ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AzureBlob exists check failed: container='{Container}', path='{Path}'", _container, path);
                return false;
            }
        }

        private BlobClient GetBlobClient(string path)
        {
            var containerClient = new BlobContainerClient(_connectionString, _container);
            return containerClient.GetBlobClient(path);
        }

        private string BuildPath(string blobName)
        {
            var normalized = CertificateStoragePaths.NormalizeBlobPath(blobName);
            if (string.IsNullOrWhiteSpace(normalized))
                return normalized;

            if (CertificateStoragePaths.HasAbsoluteStoragePrefix(normalized) || string.IsNullOrWhiteSpace(_basePath))
                return normalized;

            return $"{_basePath.TrimEnd('/')}/{normalized}";
        }
    }
}
