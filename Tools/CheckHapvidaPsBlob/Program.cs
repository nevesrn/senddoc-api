using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Configuration;

var knownTemplates = new[]
{
    "HAPVIDA_BOL_ESP_EMAIL_FINAL.ps",
    "HAPVIDA_BOL_ESP_EMAIL_HAPVIDA_FINAL.ps",
    "HAPVIDA_BOL_ESP_EMAIL_NDISP_FINAL.ps",
    "HAPVIDA_BOL_ESP_EMAIL_CCG_FINAL.ps",
    "HAPVIDA_BOL_ESP_EMAIL_CLINIPAM_FINAL.ps",
    "HAPVIDA_BOL_ESP_EMAIL_NDIMG_FINAL.ps",
    "HAPVIDA_BOL_PJ_EMAIL_NDISP.ps",
    "HAPVIDA_BOL_PJ_EMAIL_NDISP_COOP.ps",
};

var apiRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
var config = new ConfigurationBuilder()
    .SetBasePath(apiRoot)
    .AddJsonFile("appsettings.json", optional: false)
    .AddJsonFile("appsettings.Development.json", optional: true)
    .Build();

var conn = config["AzureStorage:ConnectionString"];
var container = config["AzureStorage:Container"] ?? "repositorio";
var prefix = config["HapvidaBoletos:PsBlobPrefix"] ?? "HAPVIDA_BOLETOS/PS/";

if (string.IsNullOrWhiteSpace(conn))
{
    Console.Error.WriteLine("AzureStorage:ConnectionString nao configurado.");
    return 1;
}

prefix = prefix.TrimEnd('/') + "/";
Console.WriteLine($"Container: {container}");
Console.WriteLine($"Prefixo:   {prefix}");
Console.WriteLine();

var client = new BlobContainerClient(conn, container);
if (!await client.ExistsAsync())
{
    Console.WriteLine("Container NAO existe.");
    return 2;
}

var found = new Dictionary<string, (long Size, DateTimeOffset? Modified)>(StringComparer.OrdinalIgnoreCase);
await foreach (BlobItem item in client.GetBlobsAsync(prefix: prefix))
{
    var name = item.Name;
    var fileName = name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
        ? name[prefix.Length..]
        : Path.GetFileName(name);
    found[fileName] = (item.Properties.ContentLength ?? 0, item.Properties.LastModified);
}

Console.WriteLine("=== Blobs no storage ===");
if (found.Count == 0)
    Console.WriteLine("(nenhum arquivo neste prefixo)");
else
{
    foreach (var kv in found.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
    {
        var mod = kv.Value.Modified?.ToString("yyyy-MM-dd HH:mm") ?? "-";
        Console.WriteLine($"  OK  {kv.Key,-45} {kv.Value.Size,10:N0} bytes  {mod}");
    }
}

Console.WriteLine();
Console.WriteLine("=== Catalogo esperado (OpenReadAsync) ===");
var missing = 0;
foreach (var name in knownTemplates)
{
    var blobPath = prefix + name;
    if (found.ContainsKey(name))
        Console.WriteLine($"  OK  {name}");
    else
    {
        Console.WriteLine($"  FALTA  {name}  ->  {blobPath}");
        missing++;
    }
}

Console.WriteLine();
Console.WriteLine(missing == 0
    ? "Todos os templates do catalogo estao no blob."
    : $"{missing} template(s) ausente(s) no blob — geracao PDF falhara para esses nomes.");

return missing > 0 ? 3 : 0;
