using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;

// Requer pacote: Azure.Storage.Files.Shares
// dotnet add package Azure.Storage.Files.Shares

namespace SendDoc.Api.Services
{
    public class AzureFileShareService : IAzureBlobService
    {
        private readonly string _connectionString;
        private readonly string _shareName;
        private readonly string _basePath;

        public AzureFileShareService(IConfiguration configuration)
        {
            _connectionString = configuration.GetSection("AzureFiles:ConnectionString").Value ?? string.Empty;
            _shareName = configuration.GetSection("AzureFiles:ShareName").Value ?? string.Empty;
            _basePath = configuration.GetSection("AzureFiles:BasePath").Value ?? string.Empty;
        }

        public async Task<Stream?> TryDownloadAsync(string blobName, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(_connectionString) || string.IsNullOrWhiteSpace(_shareName))
                return null;

            var useAbsolute = blobName.StartsWith("/", StringComparison.Ordinal)
                || blobName.StartsWith("COMUNICADOS/", StringComparison.OrdinalIgnoreCase);
            var relativePath = useAbsolute
                ? blobName.TrimStart('/')
                : (string.IsNullOrWhiteSpace(_basePath)
                    ? blobName
                    : $"{_basePath.Trim('/')}" + "/" + blobName);
            relativePath = relativePath.Replace("\\", "/");

            try
            {
                var fileClient = new Azure.Storage.Files.Shares.ShareFileClient(_connectionString, _shareName, relativePath);
                if (!await fileClient.ExistsAsync(ct)) return null;
                var mem = new MemoryStream();
                var download = await fileClient.DownloadAsync(cancellationToken: ct);
                await download.Value.Content.CopyToAsync(mem, ct);
                mem.Position = 0;
                return mem;
            }
            catch
            {
                return null;
            }
        }
    }
}
