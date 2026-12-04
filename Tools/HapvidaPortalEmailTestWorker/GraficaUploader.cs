using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SendDoc.HapvidaPortalEmailTestWorker;

internal sealed class GraficaUploader
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    private readonly HttpClient _http;
    private readonly IConfiguration _cfg;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt;

    public GraficaUploader(HttpClient http, IConfiguration cfg)
    {
        _http = http;
        _cfg = cfg;
        _http.Timeout = TimeSpan.FromSeconds(Math.Max(15, _cfg.GetValue("HapvidaGrafica:TimeoutSeconds", 90)));
    }

    public bool IsConfigured =>
        Has("BaseUrl") && Has("SubscriptionKey") && Has("ClientId") && Has("ClientSecret") && Has("Scope");

    public async Task<UploadResult> UploadAsync(
        string nuRemessa,
        string tpEnvio,
        int tpEspecie,
        string operador,
        Stream arquivo,
        string fileName,
        CancellationToken ct)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("HapvidaGrafica nao configurada. Use appsettings.local.json.");

        var token = await ObterTokenAsync(ct);
        var qs =
            "tpEnvio=" + Uri.EscapeDataString(tpEnvio) +
            "&tpEspecie=" + tpEspecie +
            "&nmOperador=" + Uri.EscapeDataString(operador) +
            "&nuRemessa=" + Uri.EscapeDataString(nuRemessa);
        var url = Combine(Val("BaseUrl"), "/wsnotificacaointegrada/retorno-grafica/upload?" + qs);

        using var content = new MultipartFormDataContent();
        var streamContent = new StreamContent(arquivo);
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        content.Add(streamContent, "file", fileName);

        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        AddAuth(req, token);

        using var res = await _http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        var parsed = TryDeserialize(body) ?? new UploadResult();
        parsed.HttpStatus = (int)res.StatusCode;
        if (res.IsSuccessStatusCode && !parsed.Sucesso && parsed.CdRetornoPdf.HasValue)
            parsed.Sucesso = true;
        if (!parsed.Sucesso)
        {
            parsed.Mensagem = ExtractApiMessage(body)
                ?? parsed.Mensagem
                ?? (res.IsSuccessStatusCode ? "Upload rejeitado pela Hapvida." : "HTTP " + (int)res.StatusCode);
        }
        return parsed;
    }

    private async Task<string> ObterTokenAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
            return _accessToken!;

        await _tokenLock.WaitAsync(ct);
        try
        {
            if (!string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiresAt)
                return _accessToken!;

            var url = Combine(Val("BaseUrl"), Val("TokenPath") ?? "/identity/api/v1/token");
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = Val("ClientId") ?? "",
                    ["client_secret"] = Val("ClientSecret") ?? "",
                    ["scope"] = Val("Scope") ?? ""
                })
            };
            req.Headers.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", Val("SubscriptionKey"));

            using var res = await _http.SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode)
                throw new InvalidOperationException("Falha ao obter token Hapvida HTTP " + (int)res.StatusCode);

            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            var token = doc.RootElement.TryGetProperty("access_token", out var el) ? el.GetString() : null;
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("Token Hapvida vazio.");

            var expires = 300;
            if (doc.RootElement.TryGetProperty("expires_in", out var expEl) && expEl.TryGetInt32(out var exp))
                expires = Math.Max(60, exp);

            _accessToken = token;
            _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expires - 30);
            return token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private void AddAuth(HttpRequestMessage req, string token)
    {
        req.Headers.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", Val("SubscriptionKey"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private bool Has(string name) => !string.IsNullOrWhiteSpace(Val(name));
    private string? Val(string name) => _cfg[$"HapvidaGrafica:{name}"];

    private static string Combine(string? baseUrl, string path)
    {
        var b = (baseUrl ?? "").TrimEnd('/');
        var p = path.StartsWith('/') ? path : "/" + path;
        return b + p;
    }

    private static UploadResult? TryDeserialize(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try { return JsonSerializer.Deserialize<UploadResult>(body, JsonOpts); }
        catch { return null; }
    }

    private static string? ExtractApiMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("mensagem", out var m) && m.ValueKind == JsonValueKind.String)
                return m.GetString();
            if (doc.RootElement.TryGetProperty("message", out var m2) && m2.ValueKind == JsonValueKind.String)
                return m2.GetString();
        }
        catch { /* ignore */ }
        return body.Length <= 400 ? body : body[..400];
    }
}

internal sealed class UploadResult
{
    public bool Sucesso { get; set; }
    public int? CdRetornoPdf { get; set; }
    public string? Mensagem { get; set; }
    public int HttpStatus { get; set; }
}
