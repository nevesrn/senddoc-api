using System.Text;
using System.Text.Json;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Configuration;
using SendDoc.Api.Services.ComunicadosEspeciaisImport;
using SendDoc.Api.Services.ComunicadosEspeciaisSequence;

var codigo = args.Length > 0 ? args[0].Trim() : "a9a2332fccbb4423a438fdec0a8b6e9c";
var cfg = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: true)
    .AddJsonFile("appsettings.local.json", optional: true)
    .AddJsonFile("..\\ComunicadoEspecialSequenceWorker\\appsettings.local.json", optional: true)
    .AddJsonFile("..\\..\\appsettings.json", optional: true)
    .AddEnvironmentVariables()
    .Build();

var storageConn = cfg["AzureStorage:ConnectionString"] ?? cfg["AzureFiles:ConnectionString"];
if (string.IsNullOrWhiteSpace(storageConn))
{
    Console.Error.WriteLine("AzureStorage:ConnectionString nao configurada.");
    return 1;
}

var containerName = cfg["AzureStorage:Container"] ?? "notificacao";
var joinPrefix = (cfg["ComunicadosEspeciaisSequence:JoinBlobPrefix"] ?? "COMUNICADOS").Trim().Trim('/');
var joinPath = $"{joinPrefix}/{codigo}.json";

var container = new BlobContainerClient(storageConn, containerName);
var blob = container.GetBlobClient(joinPath);
if (!await blob.ExistsAsync())
{
    Console.Error.WriteLine($"Join nao encontrado: {joinPath}");
    return 1;
}

var joinJson = (await blob.DownloadContentAsync()).Value.Content.ToString();
var jsonBytes = Encoding.UTF8.GetBytes(joinJson);

var pdfHtml = ComunicadoEspecialWhatsAppContentHelpers.ExtractPdfHtml(jsonBytes);
var emailHtml = ComunicadoEspecialWhatsAppContentHelpers.ExtractEmailHtml(jsonBytes);
var hasHtmlPdf = ComunicadoEspecialWhatsAppContentHelpers.JoinHasPreparedPdfHtml(jsonBytes);

Console.WriteLine($"Join: {joinPath}");
Console.WriteLine($"HTML len: {emailHtml.Length}, HTML_PDF len: {ComunicadoEspecialWhatsAppContentHelpers.ExtractTemplateField(jsonBytes, "HTML_PDF").Length}, hasHtmlPdf={hasHtmlPdf}");

var contentRoot = AppContext.BaseDirectory;
var webRoot = Path.Combine(contentRoot, "wwwroot");
Directory.CreateDirectory(Path.Combine(webRoot, "resources", "cert"));

var (pdf, diagnostics) = await ComunicadosEspeciaisWhatsAppLetterPdf.TryGeneratePreviewOnlyAsync(
    pdfHtml, codigo, webRoot, contentRoot, cfg, CancellationToken.None, hasHtmlPdf);

var valid = ComunicadosEspeciaisWhatsAppLetterPdf.IsValidLetterPdf(pdf, out var reason);
Console.WriteLine($"valid={valid}, reason={reason}");
Console.WriteLine($"pdfBytes={pdf?.Length ?? 0}");
Console.WriteLine(diagnostics);

if (pdf is { Length: > 0 })
{
    var outPath = Path.Combine(contentRoot, $"{codigo}_smoke.pdf");
    await File.WriteAllBytesAsync(outPath, pdf);
    Console.WriteLine($"Salvo: {outPath}");
}

return valid ? 0 : 2;
