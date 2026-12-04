using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

var argsMap = ParseArgs(args);
var csvPath = argsMap.GetValueOrDefault("csv")
    ?? @"C:\ENTRADA\PRODUCAO\08 2026\HAPVIDA\STATUS IN11\IN11.CSV";
var dryRun = argsMap.ContainsKey("dry-run");
var enqueueOnly = argsMap.ContainsKey("enqueue-only");
var processOnly = argsMap.ContainsKey("process-only");
var cdEvento = int.Parse(argsMap.GetValueOrDefault("evento") ?? "5", CultureInfo.InvariantCulture);
var minIntervalMs = int.Parse(argsMap.GetValueOrDefault("interval-ms") ?? "500", CultureInfo.InvariantCulture);
var batchSize = int.Parse(argsMap.GetValueOrDefault("batch") ?? "100", CultureInfo.InvariantCulture);

var apiRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
var config = new ConfigurationBuilder()
    .SetBasePath(apiRoot)
    .AddJsonFile("appsettings.json", optional: true)
    .AddJsonFile("appsettings.local.json", optional: true)
    .Build();

var cs = config.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(cs))
{
    Console.Error.WriteLine("DefaultConnection ausente em SendDoc.Api appsettings.");
    return 1;
}

var hapBase = config["HapvidaGrafica:BaseUrl"]?.TrimEnd('/') ?? "https://api.hapvida.com.br";
var hapSubKey = config["HapvidaGrafica:SubscriptionKey"] ?? "";
var hapClientId = config["HapvidaGrafica:ClientId"] ?? "";
var hapClientSecret = config["HapvidaGrafica:ClientSecret"] ?? "";
var hapScope = config["HapvidaGrafica:Scope"] ?? "";
var proxyBase = config["NotificacaoIn11Hapvida:ProxyBaseUrl"]
    ?? "https://apiglobalprinter.azurewebsites.net";

var useDirectHapvida = !string.IsNullOrWhiteSpace(hapSubKey)
    && !string.IsNullOrWhiteSpace(hapClientId)
    && !string.IsNullOrWhiteSpace(hapClientSecret)
    && !string.IsNullOrWhiteSpace(hapScope);

Console.WriteLine($"Modo Hapvida: {(useDirectHapvida ? "direto" : "proxy apiglobalprinter")}");
Console.WriteLine($"CSV: {csvPath}");
Console.WriteLine($"cd_evento={cdEvento} dryRun={dryRun} enqueueOnly={enqueueOnly} processOnly={processOnly}");

await using var cn = new SqlConnection(cs);
await cn.OpenAsync();

await cn.ExecuteAsync(@"
IF OBJECT_ID(N'dbo.Notificacao_In11_Hapvida_Evento', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Notificacao_In11_Hapvida_Evento (
        Id              BIGINT         IDENTITY(1,1) NOT NULL,
        NuNotificacao   INT            NOT NULL,
        X_Id_Message    AS (N'N' + CONVERT(VARCHAR(20), NuNotificacao)) PERSISTED,
        CdEvento        INT            NOT NULL CONSTRAINT DF_Notif_In11_Hap_Ev_Cd DEFAULT (5),
        Arquivo_Id      INT            NULL,
        BatchId         BIGINT         NULL,
        Source          NVARCHAR(32)   NOT NULL,
        Status          NVARCHAR(16)   NOT NULL CONSTRAINT DF_Notif_In11_Hap_Ev_St DEFAULT (N'Pending'),
        HttpStatus      INT            NULL,
        ResponseText    NVARCHAR(4000) NULL,
        Attempts        INT            NOT NULL CONSTRAINT DF_Notif_In11_Hap_Ev_Att DEFAULT (0),
        CreatedAt       DATETIME2(3)   NOT NULL CONSTRAINT DF_Notif_In11_Hap_Ev_Cr DEFAULT (SYSUTCDATETIME()),
        SentAt          DATETIME2(3)   NULL,
        CONSTRAINT PK_Notificacao_In11_Hapvida_Evento PRIMARY KEY CLUSTERED (Id),
        CONSTRAINT UQ_Notificacao_In11_Hapvida_Nu UNIQUE (NuNotificacao)
    );
    CREATE NONCLUSTERED INDEX IX_Notificacao_In11_Hapvida_Status
        ON dbo.Notificacao_In11_Hapvida_Evento (Status, Id)
        INCLUDE (NuNotificacao, CdEvento, Attempts);
END");

if (!processOnly)
{
    if (!File.Exists(csvPath))
    {
        Console.Error.WriteLine("Arquivo CSV nao encontrado.");
        return 2;
    }

    var lines = await File.ReadAllLinesAsync(csvPath);
    var nuList = lines
        .Select(l => l.Trim())
        .Where(l => !string.IsNullOrWhiteSpace(l))
        .Select(TryParseNu)
        .Where(nu => nu > 0)
        .Distinct()
        .ToList();

    Console.WriteLine($"Linhas CSV validas: {nuList.Count:N0}");

    if (!dryRun)
    {
        const int chunk = 500;
        var inserted = 0;
        for (var i = 0; i < nuList.Count; i += chunk)
        {
            var slice = nuList.Skip(i).Take(chunk).ToList();
            var values = string.Join(",", slice.Select(nu => $"({nu})"));
            inserted += await cn.ExecuteAsync($@"
INSERT INTO dbo.Notificacao_In11_Hapvida_Evento (NuNotificacao, Source, Status)
SELECT v.NuNotificacao, N'BackfillCsv', N'Pending'
FROM (VALUES {values}) v(NuNotificacao)
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.Notificacao_In11_Hapvida_Evento e WHERE e.NuNotificacao = v.NuNotificacao
);");
            if ((i / chunk) % 10 == 0)
                Console.WriteLine($"Enfileirando... {Math.Min(i + chunk, nuList.Count):N0}/{nuList.Count:N0}");
        }

        Console.WriteLine($"Novos enfileirados: {inserted:N0}");
    }
}

if (enqueueOnly)
{
    Console.WriteLine("enqueue-only — fim.");
    return 0;
}

using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
string? accessToken = null;
DateTimeOffset tokenExpires = DateTimeOffset.MinValue;

var sentTotal = 0;
var errTotal = 0;
var loop = 0;

while (true)
{
    loop++;
    var pending = (await cn.QueryAsync<(long Id, int NuNotificacao)>(@"
SELECT TOP (@take) Id, NuNotificacao
FROM dbo.Notificacao_In11_Hapvida_Evento WITH (READPAST, UPDLOCK, ROWLOCK)
WHERE Status = N'Pending' AND Attempts < 5
ORDER BY Id ASC;", new { take = batchSize })).ToList();

    if (pending.Count == 0)
    {
        Console.WriteLine($"Concluido. Enviados={sentTotal:N0} Erros={errTotal:N0}");
        break;
    }

    Console.WriteLine($"Lote {loop}: {pending.Count} pendentes...");

    foreach (var row in pending)
    {
        if (dryRun)
        {
            Console.WriteLine($"[DRY] nu={row.NuNotificacao}");
            continue;
        }

        await Task.Delay(minIntervalMs);

        int httpStatus;
        string resp;
        try
        {
            if (useDirectHapvida)
            {
                (accessToken, tokenExpires) = await EnsureTokenAsync(
                    http, hapBase, hapSubKey, hapClientId, hapClientSecret, hapScope, accessToken, tokenExpires);
                (httpStatus, resp) = await PostDirectAsync(http, hapBase, hapSubKey, accessToken!, cdEvento, row.NuNotificacao);
            }
            else
            {
                (httpStatus, resp) = await GetProxyAsync(http, proxyBase, cdEvento, row.NuNotificacao);
            }
        }
        catch (Exception ex)
        {
            errTotal++;
            await cn.ExecuteAsync(@"
UPDATE dbo.Notificacao_In11_Hapvida_Evento
   SET Attempts = Attempts + 1,
       ResponseText = @resp,
       Status = CASE WHEN Attempts + 1 >= 5 THEN N'Error' ELSE N'Pending' END
 WHERE Id = @id;", new { id = row.Id, resp = Trunc(ex.Message) });
            Console.WriteLine($"[ERR] nu={row.NuNotificacao} {ex.Message}");
            continue;
        }

        if (httpStatus >= 200 && httpStatus < 300)
        {
            sentTotal++;
            await cn.ExecuteAsync(@"
UPDATE dbo.Notificacao_In11_Hapvida_Evento
   SET Status = N'Sent', Attempts = Attempts + 1, HttpStatus = @http, ResponseText = @resp, SentAt = SYSUTCDATETIME()
 WHERE Id = @id;", new { id = row.Id, http = httpStatus, resp = Trunc(resp) });
            if (sentTotal % 100 == 0)
                Console.WriteLine($"[OK] progresso sent={sentTotal:N0} err={errTotal:N0} ultimo={row.NuNotificacao}");
        }
        else
        {
            errTotal++;
            await cn.ExecuteAsync(@"
UPDATE dbo.Notificacao_In11_Hapvida_Evento
   SET Attempts = Attempts + 1, HttpStatus = @http, ResponseText = @resp,
       Status = CASE WHEN Attempts + 1 >= 5 THEN N'Error' ELSE N'Pending' END
 WHERE Id = @id;", new { id = row.Id, http = httpStatus, resp = Trunc(resp) });
            Console.WriteLine($"[HTTP {httpStatus}] nu={row.NuNotificacao} {Trunc(resp)}");
        }
    }
}

return 0;

static Dictionary<string, string> ParseArgs(string[] argv)
{
    var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (var i = 0; i < argv.Length; i++)
    {
        var a = argv[i];
        if (!a.StartsWith("--", StringComparison.Ordinal))
            continue;
        var key = a[2..];
        if (i + 1 < argv.Length && !argv[i + 1].StartsWith("--", StringComparison.Ordinal))
            map[key] = argv[++i];
        else
            map[key] = "1";
    }
    return map;
}

static int TryParseNu(string line)
{
    var s = line.Trim();
    if (s.StartsWith("N", StringComparison.OrdinalIgnoreCase))
        s = s[1..];
    return int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var nu) && nu > 0 ? nu : 0;
}

static string Trunc(string? s) => string.IsNullOrEmpty(s) ? "" : (s.Length <= 3900 ? s : s[..3900]);

static async Task<(string? Token, DateTimeOffset Expires)> EnsureTokenAsync(
    HttpClient http,
    string baseUrl,
    string subKey,
    string clientId,
    string clientSecret,
    string scope,
    string? currentToken,
    DateTimeOffset currentExpires)
{
    if (!string.IsNullOrWhiteSpace(currentToken) && DateTimeOffset.UtcNow < currentExpires)
        return (currentToken, currentExpires);

    using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/identity/api/v1/token")
    {
        Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["scope"] = scope
        })
    };
    req.Headers.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", subKey);
    using var res = await http.SendAsync(req);
    var body = await res.Content.ReadAsStringAsync();
    res.EnsureSuccessStatusCode();
    using var doc = JsonDocument.Parse(body);
    var token = doc.RootElement.GetProperty("access_token").GetString();
    var expires = 300;
    if (doc.RootElement.TryGetProperty("expires_in", out var expEl) && expEl.TryGetInt32(out var exp))
        expires = Math.Max(60, exp);
    return (token, DateTimeOffset.UtcNow.AddSeconds(expires - 30));
}

static async Task<(int HttpStatus, string Body)> PostDirectAsync(
    HttpClient http, string baseUrl, string subKey, string token, int cdEvento, int nuNotificacao)
{
    using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/wsnotificacaointegrada/grafica/incluiNotificacao")
    {
        Content = JsonContent.Create(new { cd_evento = cdEvento, nu_notificacao = nuNotificacao })
    };
    req.Headers.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", subKey);
    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    using var res = await http.SendAsync(req);
    var body = await res.Content.ReadAsStringAsync();
    return ((int)res.StatusCode, body);
}

static async Task<(int HttpStatus, string Body)> GetProxyAsync(
    HttpClient http, string proxyBase, int cdEvento, int nuNotificacao)
{
    var url = $"{proxyBase.TrimEnd('/')}/api/hapvida/wsnotificacao/incluiNotificacao/{cdEvento}/{nuNotificacao}";
    using var res = await http.GetAsync(url);
    var body = await res.Content.ReadAsStringAsync();
    return ((int)res.StatusCode, body);
}
