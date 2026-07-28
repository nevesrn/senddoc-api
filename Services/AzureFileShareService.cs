using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Azure.Storage.Files.Shares;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

// Requer pacote: Azure.Storage.Files.Shares
// dotnet add package Azure.Storage.Files.Shares

namespace SendDoc.Api.Services
{
    public sealed class AzureFileShareAccessException : Exception
    {
        public AzureFileShareAccessException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    public class AzureFileShareService : IAzureBlobService
    {
        private readonly string _connectionString;
        private readonly string _shareName;
        private readonly string _basePath;
        private readonly string _mountRootPath;
        private readonly ILogger<AzureFileShareService> _logger;

        public AzureFileShareService(IConfiguration configuration, ILogger<AzureFileShareService> logger)
        {
            _connectionString = configuration.GetSection("AzureFiles:ConnectionString").Value ?? string.Empty;
            _shareName = configuration.GetSection("AzureFiles:ShareName").Value ?? string.Empty;
            _basePath = configuration.GetSection("AzureFiles:BasePath").Value ?? string.Empty;
            _mountRootPath =
                configuration.GetSection("AzureFiles:MountRootPath").Value ??
                configuration.GetSection("Certificado:MountRootPath").Value ??
                string.Empty;
            _logger = logger;
        }

        public async Task<Stream?> TryDownloadAsync(string blobName, CancellationToken ct)
        {
            var relativePath = BuildRelativePath(blobName);
            var mountPath = BuildMountPath(relativePath);
            if (!string.IsNullOrWhiteSpace(mountPath) && File.Exists(mountPath))
            {
                _logger.LogInformation("AzureFiles mount HIT: {Path}", mountPath);
                var bytes = await File.ReadAllBytesAsync(mountPath, ct);
                return new MemoryStream(bytes);
            }

            if (!string.IsNullOrWhiteSpace(_mountRootPath))
                _logger.LogInformation("AzureFiles mount MISS: root='{Root}', relative='{RelativePath}', resolved='{Path}'",
                    _mountRootPath, relativePath, mountPath ?? "");

            if (string.IsNullOrWhiteSpace(_connectionString) || string.IsNullOrWhiteSpace(_shareName))
                return null;

            try
            {
                _logger.LogInformation("AzureFiles SDK fallback: share='{ShareName}', relative='{RelativePath}'", _shareName, relativePath);
                var fileClient = new Azure.Storage.Files.Shares.ShareFileClient(_connectionString, _shareName, relativePath);
                if (!await fileClient.ExistsAsync(ct)) return null;
                var mem = new MemoryStream();
                var download = await fileClient.DownloadAsync(cancellationToken: ct);
                await download.Value.Content.CopyToAsync(mem, ct);
                mem.Position = 0;
                return mem;
            }
            catch (Exception ex)
            {
                throw new AzureFileShareAccessException("Falha ao acessar o storage. Tente novamente mais tarde.", ex);
            }
        }

        public async Task UploadAsync(string blobName, byte[] bytes, CancellationToken ct)
        {
            var relativePath = BuildRelativePath(blobName);
            var mountPath = BuildMountPath(relativePath);
            if (!string.IsNullOrWhiteSpace(mountPath))
            {
                var directory = Path.GetDirectoryName(mountPath);
                if (!string.IsNullOrWhiteSpace(directory))
                    Directory.CreateDirectory(directory);

                await File.WriteAllBytesAsync(mountPath, bytes, ct);
                return;
            }
            if (string.IsNullOrWhiteSpace(_connectionString) || string.IsNullOrWhiteSpace(_shareName))
                throw new InvalidOperationException("Azure Files não configurado.");

            try
            {
                await EnsureDirectoryHierarchyAsync(relativePath, ct);

                var fileClient = new ShareFileClient(_connectionString, _shareName, relativePath);
                await fileClient.CreateAsync(bytes.Length, cancellationToken: ct);
                const int chunkSize = 4 * 1024 * 1024;
                for (var offset = 0; offset < bytes.Length; offset += chunkSize)
                {
                    var count = Math.Min(chunkSize, bytes.Length - offset);
                    using var mem = new MemoryStream(bytes, offset, count, writable: false);
                    await fileClient.UploadRangeAsync(new Azure.HttpRange(offset, count), mem, cancellationToken: ct);
                }
            }
            catch (Exception ex)
            {
                throw new AzureFileShareAccessException("Falha ao gravar o JSON no storage. Tente novamente mais tarde.", ex);
            }
        }

        public async Task<bool> ExistsAsync(string blobName, CancellationToken ct)
        {
            var relativePath = BuildRelativePath(blobName);
            var mountPath = BuildMountPath(relativePath);
            if (!string.IsNullOrWhiteSpace(mountPath) && File.Exists(mountPath))
                return true;

            if (string.IsNullOrWhiteSpace(_connectionString) || string.IsNullOrWhiteSpace(_shareName))
                return false;

            try
            {
                var fileClient = new ShareFileClient(_connectionString, _shareName, relativePath);
                return await fileClient.ExistsAsync(ct);
            }
            catch
            {
                return false;
            }
        }

        public async Task DeleteIfExistsAsync(string blobName, CancellationToken ct)
        {
            var relativePath = BuildRelativePath(blobName);
            var mountPath = BuildMountPath(relativePath);
            if (!string.IsNullOrWhiteSpace(mountPath) && File.Exists(mountPath))
            {
                File.Delete(mountPath);
                return;
            }

            if (string.IsNullOrWhiteSpace(_connectionString) || string.IsNullOrWhiteSpace(_shareName))
                return;

            try
            {
                var fileClient = new Azure.Storage.Files.Shares.ShareFileClient(_connectionString, _shareName, relativePath);
                await fileClient.DeleteIfExistsAsync(cancellationToken: ct);
            }
            catch (Exception ex)
            {
                throw new AzureFileShareAccessException("Falha ao excluir arquivo no storage.", ex);
            }
        }

        private async Task EnsureDirectoryHierarchyAsync(string relativePath, CancellationToken ct)
        {
            var normalized = relativePath.Replace("\\", "/");
            var lastSlash = normalized.LastIndexOf('/');
            if (lastSlash <= 0)
                return;

            var directoryPath = normalized[..lastSlash];
            var shareClient = new ShareClient(_connectionString, _shareName);
            var parts = directoryPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var cumulative = string.Empty;

            foreach (var part in parts)
            {
                cumulative = string.IsNullOrEmpty(cumulative) ? part : $"{cumulative}/{part}";
                var dirClient = shareClient.GetDirectoryClient(cumulative);
                await dirClient.CreateIfNotExistsAsync(cancellationToken: ct);
            }
        }

        private string BuildRelativePath(string blobName)
        {
            var useAbsolute = blobName.StartsWith("/", StringComparison.Ordinal)
                || blobName.StartsWith("COMUNICADOS/", StringComparison.OrdinalIgnoreCase)
                || blobName.StartsWith("COMUNICADOS_IMPORT/", StringComparison.OrdinalIgnoreCase)
                || blobName.StartsWith("NOT PROCESSANDO/", StringComparison.OrdinalIgnoreCase)
                || blobName.StartsWith("NOT PROCESSADO/", StringComparison.OrdinalIgnoreCase);
            var relativePath = useAbsolute
                ? blobName.TrimStart('/')
                : (string.IsNullOrWhiteSpace(_basePath)
                    ? blobName
                    : $"{_basePath.Trim('/')}" + "/" + blobName);
            return relativePath.Replace("\\", "/");
        }

        private string? BuildMountPath(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(_mountRootPath))
                return null;

            var root = ResolveMountRoot(_mountRootPath);
            if (string.IsNullOrWhiteSpace(root))
                return null;

            var safeRelative = relativePath.Replace("\\", "/").TrimStart('/');
            return Path.Combine(root, safeRelative.Replace('/', Path.DirectorySeparatorChar));
        }

        private static string ResolveMountRoot(string configuredRoot)
        {
            var root = configuredRoot.Trim().TrimEnd('\\', '/');
            if (string.IsNullOrWhiteSpace(root))
                return string.Empty;

            if (Path.IsPathRooted(root))
                return Directory.Exists(root) ? root : string.Empty;

            if (Directory.Exists(root))
                return Path.GetFullPath(root);

            var unixRoot = "/" + root.TrimStart('/');
            if (Directory.Exists(unixRoot))
                return unixRoot;

            return string.Empty;
        }
    }
}
