using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Storage.Blobs;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using SendDoc.Api.Services;

namespace NotificacaoCertificadoBatch;

internal static class BlobJsonSync
{
    private static readonly HashSet<string> CertEvents = new(StringComparer.OrdinalIgnoreCase)
        { "delivered", "open", "click" };

    public static async Task<SyncReport> SyncAsync(
        IConfiguration cfg,
        IEnumerable<string> nuList,
        string localJsonDir,
        CancellationToken ct)
    {
        var report = new SyncReport();
        var cs = cfg.GetConnectionString("DefaultConnection")
                   ?? throw new InvalidOperationException("DefaultConnection ausente.");
        var storageConn = cfg["AzureStorage:ConnectionString"]
                          ?? throw new InvalidOperationException("AzureStorage:ConnectionString ausente.");
        var containerName = cfg["AzureStorage:Container"] ?? "repositorio";
        var container = new BlobContainerClient(storageConn, containerName);

        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);

        foreach (var nuRaw in nuList)
        {
            var nu = nuRaw.Trim();
            if (nu.Length == 0) continue;
            var xId = nu.StartsWith("N", StringComparison.OrdinalIgnoreCase) ? nu : "N" + nu;
            var localPath = Path.Combine(localJsonDir, xId + ".json");

            var (statusEnvio, arquivoNome, dthrStatus) = await LoadEmailRowAsync(cn, xId, ct);
            report.Rows.Add(new SyncRow(xId, statusEnvio, arquivoNome, "inicio", null));

            byte[]? jsonBytes = null;
            string? source = null;

            if (File.Exists(localPath))
            {
                jsonBytes = await File.ReadAllBytesAsync(localPath, ct);
                source = "local";
            }

            foreach (var blobPath in CertificateStoragePaths.BuildNotificationJsonCandidates(nu, arquivoNome, cfg))
            {
                var blob = container.GetBlobClient(blobPath.Replace('\\', '/').TrimStart('/'));
                if (!await blob.ExistsAsync(ct)) continue;
                var dl = await blob.DownloadContentAsync(ct);
                var blobBytes = dl.Value.Content.ToArray();
                if (HasCertEvent(blobBytes))
                {
                    jsonBytes = blobBytes;
                    source = "blob:" + blobPath;
                    break;
                }
                if (jsonBytes is null || CountCertEvents(jsonBytes) == 0)
                {
                    jsonBytes = blobBytes;
                    source = "blob:" + blobPath;
                }
            }

            if (jsonBytes is null)
            {
                report.Rows[^1] = report.Rows[^1] with { Result = "sem_json", Detail = null };
                continue;
            }

            if (CountCertEvents(jsonBytes) == 0 && statusEnvio is 12 or 13 or 14)
            {
                if (TryInjectDeliveredFromSql(jsonBytes, xId, statusEnvio, dthrStatus, out var patched))
                {
                    jsonBytes = patched;
                    source = (source ?? "local") + "+sql_delivered";
                }
            }

            Directory.CreateDirectory(localJsonDir);
            await File.WriteAllBytesAsync(localPath, jsonBytes, ct);

            var events = ListEvents(jsonBytes);
            var certOk = events.Any(e => CertEvents.Contains(e));
            report.Rows[^1] = report.Rows[^1] with
            {
                Result = certOk ? "sync_ok" : "sync_sem_evento_cert",
                Detail = $"{source} eventos=[{string.Join(',', events)}]"
            };
            if (certOk) report.Certifiable++;
            else report.NotCertifiable++;
        }

        return report;
    }

    private static async Task<(int Status, string? Arquivo, long? Dthr)> LoadEmailRowAsync(
        SqlConnection cn, string xId, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(@"
SELECT TOP 1 e.StatusEnvio, ea.Arquivo_Nome, e.dthrstatus
FROM dbo.Emails e WITH (NOLOCK)
LEFT JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = e.Arquivo_id
WHERE e.X_Id_Message = @x
ORDER BY e.dtEnvio DESC", cn);
        cmd.CommandTimeout = 30;
        cmd.Parameters.AddWithValue("@x", xId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
            return (0, null, null);
        var status = r.IsDBNull(0) ? 0 : Convert.ToInt32(r.GetValue(0));
        var arq = r.IsDBNull(1) ? null : r.GetString(1)?.Trim();
        long? dthr = null;
        if (!r.IsDBNull(2))
        {
            var v = r.GetValue(2);
            if (v is long l) dthr = l;
            else if (long.TryParse(v?.ToString(), out var p)) dthr = p;
        }
        return (status, arq, dthr);
    }

    private static bool HasCertEvent(byte[] json) => CountCertEvents(json) > 0;

    private static int CountCertEvents(byte[] json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("eventos", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return 0;
            var n = 0;
            foreach (var e in arr.EnumerateArray())
            {
                var ev = e.TryGetProperty("event", out var p) ? p.GetString()?.ToLowerInvariant() : null;
                if (ev != null && CertEvents.Contains(ev)) n++;
            }
            return n;
        }
        catch { return 0; }
    }

    private static List<string> ListEvents(byte[] json)
    {
        var list = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("eventos", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return list;
            foreach (var e in arr.EnumerateArray())
            {
                var ev = e.TryGetProperty("event", out var p) ? p.GetString()?.ToLowerInvariant() : null;
                if (!string.IsNullOrWhiteSpace(ev) && !list.Contains(ev, StringComparer.OrdinalIgnoreCase))
                    list.Add(ev);
            }
        }
        catch { }
        return list;
    }

    /// <summary>Quando SQL ja marca entregue/aberto mas JOIN nao recebeu webhook — sintetiza delivered a partir de processed + dthrstatus.</summary>
    private static bool TryInjectDeliveredFromSql(
        byte[] jsonBytes,
        string xId,
        int statusEnvio,
        long? dthrStatus,
        out byte[] patched)
    {
        patched = jsonBytes;
        try
        {
            var root = JsonNode.Parse(jsonBytes) as JsonObject;
            if (root is null) return false;
            var eventos = root["eventos"] as JsonArray ?? new JsonArray();
            if (root["eventos"] is null)
                root["eventos"] = eventos;

            foreach (var node in eventos)
            {
                if (node is JsonObject o &&
                    string.Equals(o["event"]?.GetValue<string>(), "delivered", StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            JsonObject? template = null;
            foreach (var node in eventos)
            {
                if (node is JsonObject o &&
                    string.Equals(o["event"]?.GetValue<string>(), "processed", StringComparison.OrdinalIgnoreCase))
                {
                    template = o.DeepClone() as JsonObject;
                    break;
                }
            }

            template ??= new JsonObject { ["X_Id_Message"] = xId };

            var ts = dthrStatus ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            template["event"] = statusEnvio switch
            {
                14 => "open",
                13 => "click",
                _ => "delivered"
            };
            template["timestamp"] = ts;
            if (template["X_Id_Message"] is null)
                template["X_Id_Message"] = xId;

            eventos.Add(template);
            patched = Encoding.UTF8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return true;
        }
        catch
        {
            return false;
        }
    }
}

internal sealed record SyncReport
{
    public List<SyncRow> Rows { get; } = new();
    public int Certifiable { get; set; }
    public int NotCertifiable { get; set; }
}

internal sealed record SyncRow(string XId, int StatusEnvio, string? Arquivo, string Result, string? Detail);
