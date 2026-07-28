using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Configuration;

var defaultLocal = @"C:\ENTRADA\RESOURCES\resource\hapvida_resource.txt";
var localPath = args.Length > 0 && !args[0].StartsWith('-') ? args[0] : defaultLocal;

var apiRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
var config = new ConfigurationBuilder()
    .SetBasePath(apiRoot)
    .AddJsonFile("appsettings.json", optional: false)
    .AddJsonFile("appsettings.Development.json", optional: true)
    .Build();

var conn = config["AzureStorage:ConnectionString"];
var container = config["AzureStorage:Container"] ?? "repositorio";
var blobPath = config["HapvidaBoletos:ResourceBlobPath"] ?? "HAPVIDA_BOLETOS/RESOURCE/hapvida_resource.txt";

if (string.IsNullOrWhiteSpace(conn))
{
    Console.Error.WriteLine("AzureStorage:ConnectionString nao configurado.");
    return 1;
}

if (!File.Exists(localPath))
{
    Console.Error.WriteLine($"Arquivo local nao encontrado: {localPath}");
    return 2;
}

var bytes = await File.ReadAllBytesAsync(localPath);
var lineCount = File.ReadLines(localPath).Count(l => !string.IsNullOrWhiteSpace(l) && l.Contains('#'));

Console.WriteLine($"Local:  {localPath}");
Console.WriteLine($"Blob:   {container}/{blobPath}");
Console.WriteLine($"Linhas: {lineCount} (aprox.)");
Console.WriteLine($"Bytes:  {bytes.Length:N0}");
Console.WriteLine();

var client = new BlobContainerClient(conn, container);
var blob = client.GetBlobClient(blobPath);
await blob.UploadAsync(new BinaryData(bytes), overwrite: true);

var props = await blob.GetPropertiesAsync();
Console.WriteLine("Upload concluido.");
Console.WriteLine($"  Tamanho: {props.Value.ContentLength:N0} bytes");
Console.WriteLine($"  Modificado: {props.Value.LastModified:yyyy-MM-dd HH:mm:ss} UTC");
return 0;
