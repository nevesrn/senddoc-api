using Azure.Storage.Blobs;
using SendDoc.Api.Services;

namespace SendDoc.Api.Services.ComunicadosEspeciaisSequence;

internal static class ComunicadoEspecialJoinJsonReader
{
    public static async Task<string?> DownloadJoinJsonAsync(IConfiguration cfg, string joinPrefix, string codigo, CancellationToken ct)
    {
        var connectionString = FirstNonEmpty(
            cfg["AzureStorage:ConnectionString"],
            cfg["AzureFiles:ConnectionString"]);

        var container = cfg["AzureStorage:Container"] ?? "repositorio";
        if (string.IsNullOrWhiteSpace(connectionString))
            return null;

        try
        {
            var containerClient = new BlobContainerClient(connectionString, container);
            foreach (var blobPath in CertificateStoragePaths.BuildComunicadoJsonCandidates(codigo, cfg))
            {
                var blob = containerClient.GetBlobClient(blobPath);
                if (!await blob.ExistsAsync(ct))
                    continue;

                var response = await blob.DownloadContentAsync(ct);
                return response.Value.Content.ToString();
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }

        return null;
    }
}
