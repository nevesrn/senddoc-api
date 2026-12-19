using System.Text.Json;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

var cfgPath = @"\\192.168.18.101\SendDocDeploy\SendGridWebhookProcessor\appsettings.json";
using var cfgDoc = JsonDocument.Parse(File.ReadAllText(cfgPath));
var root = cfgDoc.RootElement;
var cs = root.GetProperty("AzureStorage").GetProperty("ConnectionString").GetString()!;
var containerName = root.GetProperty("BlobQueue").GetProperty("Container").GetString()!;
var container = new BlobContainerClient(cs, containerName);

foreach (var day in new[] { "2026/12/12", "2026/12/13", "2026/12/14" })
{
    var prefix = $"sendgrid/auditoria/{day}/";
    var any = false;
    await foreach (var item in container.GetBlobsAsync(prefix: prefix, traits: BlobTraits.None))
    {
        any = true;
        var client = container.GetBlobClient(item.Name);
        var props = await client.GetPropertiesAsync();
        props.GetRawResponse().Headers.TryGetValue("x-ms-blob-committed-block-count", out var blocks);
        Console.WriteLine($"{item.Name} bytes={props.Value.ContentLength} blocos={blocks}");
    }
    if (!any)
        Console.WriteLine($"{prefix} AUSENTE");
}
