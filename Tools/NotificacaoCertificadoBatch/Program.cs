using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using NotificacaoCertificadoBatch;
using SendDoc.Api.Services;

string? GetArg(string name)
{
    for (var i = 0; i < args.Length - 1; i++)
        if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            return args[i + 1];
    return null;
}

var jsonDir = GetArg("--json-dir") ?? @"C:\ENTRADA\ENVIOS_HAPVIDA\GRAVALOGS\PROCESSADO\storage";
var csvPath = GetArg("--csv") ?? Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Tools", "_check_cert_json_result.csv");
var outDir = GetArg("--out") ?? Path.Combine(jsonDir, "..", "certificados_gerados");
var limit = int.TryParse(GetArg("--limit"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var lim) ? lim : int.MaxValue;

csvPath = Path.GetFullPath(csvPath);
outDir = Path.GetFullPath(outDir);
jsonDir = Path.GetFullPath(jsonDir);
Directory.CreateDirectory(outDir);

var contentRoot = AppContext.BaseDirectory;
var webRoot = Path.Combine(contentRoot, "wwwroot");
var gsPath = Path.Combine(webRoot, "tools", "gs", "gswin64c.exe");
var cfg = new ConfigurationBuilder()
    .SetBasePath(contentRoot)
    .AddJsonFile("appsettings.json", optional: true)
    .AddJsonFile(Path.Combine(contentRoot, "..", "..", "..", "appsettings.json"), optional: true)
    .AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Certificado:GhostscriptPath"] = gsPath,
        ["Certificado:DinkToPdf:Enabled"] = "true",
        ["Certificado:DinkToPdf:NativePath"] = Path.Combine("wwwroot", "tools", "wkhtmltox", "win64"),
        ["Certificado:UsePsForm"] = "true",
        ["Certificado:FormFile"] = Path.Combine("wwwroot", "resources", "cert", "HAPVIDA_CERTIFICADO_form.ps")
    })
    .AddEnvironmentVariables()
    .Build();

var env = new BatchWebHostEnvironment
{
    ContentRootPath = contentRoot,
    WebRootPath = webRoot,
    ContentRootFileProvider = new PhysicalFileProvider(contentRoot),
    WebRootFileProvider = new PhysicalFileProvider(webRoot),
    ApplicationName = "NotificacaoCertificadoBatch",
    EnvironmentName = "Production"
};

var auditOut = GetArg("--audit-out");
if (args.Any(a => string.Equals(a, "--audit", StringComparison.OrdinalIgnoreCase)))
{
    var auditCsv = Path.GetFullPath(auditOut ?? Path.Combine(Path.GetDirectoryName(csvPath) ?? ".", "_audit_certificados_planilha.csv"));
    return await CertificadoAudit.RunAsync(cfg, csvPath, jsonDir, auditCsv, CancellationToken.None);
}

var certSvc = new CertificateService(cfg, env);
var syncBlob = args.Any(a => string.Equals(a, "--sync-blob", StringComparison.OrdinalIgnoreCase));
var forceAll = args.Any(a => string.Equals(a, "--force", StringComparison.OrdinalIgnoreCase));

if (syncBlob)
{
    var nuFromCsv = ReadCsv(csvPath).Select(r => r.Nu.Trim()).Where(n => n.Length > 0).ToList();
    Console.WriteLine($"Sincronizando JSON (blob/SQL) para {nuFromCsv.Count} notificacao(oes)...");
    var sync = await BlobJsonSync.SyncAsync(cfg, nuFromCsv, jsonDir, CancellationToken.None);
    foreach (var row in sync.Rows)
        Console.WriteLine($"{row.XId} sql={row.StatusEnvio} => {row.Result} {row.Detail}");
    Console.WriteLine($"Sync: certificavel={sync.Certifiable} sem_evento={sync.NotCertifiable}");
}

var rows = ReadCsv(csvPath)
    .Where(r => forceAll || string.Equals(r.Certificavel, "Sim", StringComparison.OrdinalIgnoreCase))
    .Take(limit)
    .ToList();
if (rows.Count == 0)
{
    Console.Error.WriteLine($"Nenhuma linha Certificavel=Sim em {csvPath}");
    return 1;
}

var logPath = Path.Combine(outDir, $"batch_{DateTime.Now:yyyyMMdd_HHmmss}.log");
await using var log = new StreamWriter(logPath, false, Encoding.UTF8);
var ok = 0;
var fail = 0;

Console.WriteLine($"Gerando {rows.Count} certificado(s). JSON: {jsonDir}");
Console.WriteLine($"Saida: {outDir}");

foreach (var row in rows)
{
    var nu = row.Nu.Trim();
    var jsonPath = Path.Combine(jsonDir, $"N{nu}.json");
    if (!File.Exists(jsonPath))
    {
        fail++;
        await log.WriteLineAsync($"{nu};FAIL;json_ausente;{jsonPath}");
        Console.WriteLine($"[{nu}] FAIL json ausente");
        continue;
    }

    if (!JsonHasCertEvent(jsonPath))
    {
        fail++;
        await log.WriteLineAsync($"{nu};FAIL;sem_delivered_open_click");
        Console.WriteLine($"[{nu}] FAIL sem delivered/open/click no JSON (rode com --sync-blob ou corrija JOIN)");
        continue;
    }

    try
    {
        await using var fs = File.OpenRead(jsonPath);
        var pdf = await certSvc.TryGenerateAsync(fs, CancellationToken.None);
        if (pdf is null or { Length: 0 })
        {
            fail++;
            await log.WriteLineAsync($"{nu};FAIL;pdf_nulo");
            Console.WriteLine($"[{nu}] FAIL pdf nulo");
            continue;
        }

        var outFile = Path.Combine(outDir, $"certificado_{nu}.pdf");
        await File.WriteAllBytesAsync(outFile, pdf);
        ok++;
        await log.WriteLineAsync($"{nu};OK;{outFile};bytes={pdf.Length}");
        Console.WriteLine($"[{nu}] OK ({pdf.Length} bytes)");
    }
    catch (Exception ex)
    {
        fail++;
        await log.WriteLineAsync($"{nu};FAIL;{ex.GetType().Name};{ex.Message}");
        Console.WriteLine($"[{nu}] FAIL {ex.Message}");
    }
}

await log.WriteLineAsync($"TOTAL ok={ok} fail={fail}");
Console.WriteLine($"Concluido: ok={ok} fail={fail}. Log: {logPath}");
return fail > 0 ? 2 : 0;

static bool JsonHasCertEvent(string jsonPath)
{
    try
    {
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(jsonPath));
        if (!doc.RootElement.TryGetProperty("eventos", out var arr) || arr.ValueKind != System.Text.Json.JsonValueKind.Array)
            return false;
        foreach (var e in arr.EnumerateArray())
        {
            var ev = e.TryGetProperty("event", out var p) ? p.GetString()?.ToLowerInvariant() : null;
            if (ev is "delivered" or "open" or "click") return true;
        }
    }
    catch { }
    return false;
}

static IEnumerable<CsvRow> ReadCsv(string path)
{
    if (!File.Exists(path))
        throw new FileNotFoundException("CSV nao encontrado", path);
    var lines = File.ReadAllLines(path, Encoding.UTF8);
    if (lines.Length < 2) yield break;
    for (var i = 1; i < lines.Length; i++)
    {
        var parts = ParseCsvLine(lines[i]);
        if (parts.Count < 4) continue;
        yield return new CsvRow(parts[0], parts[1], parts[2], parts[3]);
    }
}

static List<string> ParseCsvLine(string line)
{
    var result = new List<string>();
    var sb = new StringBuilder();
    var inQuotes = false;
    for (var i = 0; i < line.Length; i++)
    {
        var c = line[i];
        if (c == '"')
        {
            inQuotes = !inQuotes;
            continue;
        }
        if (c == ',' && !inQuotes)
        {
            result.Add(sb.ToString());
            sb.Clear();
            continue;
        }
        sb.Append(c);
    }
    result.Add(sb.ToString());
    return result;
}

internal sealed record CsvRow(string Nu, string Json, string Certificavel, string Eventos);

internal sealed class BatchWebHostEnvironment : IWebHostEnvironment
{
    public required string ApplicationName { get; set; }
    public required IFileProvider ContentRootFileProvider { get; set; }
    public required string ContentRootPath { get; set; }
    public required string EnvironmentName { get; set; }
    public required IFileProvider WebRootFileProvider { get; set; }
    public required string WebRootPath { get; set; }
}
