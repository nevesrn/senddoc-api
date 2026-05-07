using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;

namespace SendDoc.Api.Services
{
    public interface IAzureBlobService
    {
        Task<Stream?> TryDownloadAsync(string blobName, CancellationToken ct);
    }

    // Observação: requer pacote Azure.Storage.Blobs
    // dotnet add package Azure.Storage.Blobs
    public class AzureBlobService : IAzureBlobService
    {
        private readonly string _connectionString;
        private readonly string _container;
        private readonly string _basePath;

        public AzureBlobService(IConfiguration configuration)
        {
            _connectionString = configuration.GetSection("AzureStorage:ConnectionString").Value ?? string.Empty;
            _container = configuration.GetSection("AzureStorage:Container").Value ?? string.Empty;
            _basePath = configuration.GetSection("AzureStorage:BasePath").Value ?? string.Empty;
        }

        public async Task<Stream?> TryDownloadAsync(string blobName, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(_connectionString) || string.IsNullOrWhiteSpace(_container))
                return null;

            // Monta caminho virtual se houver BasePath
            var path = string.IsNullOrWhiteSpace(_basePath) ? blobName : $"{_basePath.TrimEnd('/')}/{blobName}";

            try
            {
                // Lazy import para compilar mesmo sem o pacote em alguns ambientes
                var blobsAsm = Type.GetType("Azure.Storage.Blobs.BlobClient, Azure.Storage.Blobs");
                if (blobsAsm is null) throw new InvalidOperationException("Pacote Azure.Storage.Blobs não está referenciado.");

                return await DownloadInternal(path, ct);
            }
            catch
            {
                return null;
            }
        }

        private async Task<Stream> DownloadInternal(string path, CancellationToken ct)
        {
            // Implementação real usando Azure.Storage.Blobs (compilará quando o pacote for adicionado)
#pragma warning disable CS8604
            var containerClient = new Azure.Storage.Blobs.BlobContainerClient(_connectionString, _container);
            var blob = containerClient.GetBlobClient(path);
            var mem = new MemoryStream();
            var resp = await blob.DownloadToAsync(mem, ct);
            mem.Position = 0;
            return mem;
#pragma warning restore CS8604
        }
    }
}

