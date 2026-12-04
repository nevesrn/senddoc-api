using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace SendDoc.Api.Services.HapvidaBoletos;

public interface IHapvidaGraficaClient
{
    bool IsConfigured { get; }
    Task<HapvidaGraficaUploadResult> UploadAsync(
        string nuRemessa,
        string tpEnvio,
        int tpEspecie,
        string nmOperador,
        Stream arquivo,
        string fileName,
        CancellationToken ct);
    Task<HapvidaGraficaStatusResult> GetStatusAsync(string nuRemessa, CancellationToken ct);
    Task<HapvidaGraficaFinalizarResult> FinalizarAsync(string nuRemessa, CancellationToken ct);
    Task<HapvidaIncluiNotificacaoResult> IncluiNotificacaoAsync(int cdEvento, int nuNotificacao, CancellationToken ct);
    Task<object> PingAsync(CancellationToken ct);
}

public sealed class HapvidaGraficaClient : IHapvidaGraficaClient
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    private readonly HttpClient _http;
    private readonly HapvidaGraficaOptions _opt;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _tokenExpiresAt;

    public HapvidaGraficaClient(HttpClient http, IOptions<HapvidaGraficaOptions> options)
    {
        _http = http;
        _opt = options.Value;
        _http.Timeout = TimeSpan.FromSeconds(Math.Max(15, _opt.TimeoutSeconds));
    }

    public bool IsConfigured => _opt.IsConfigured;

    public async Task<object> PingAsync(CancellationToken ct)
    {
        EnsureConfigured();
        var token = await ObterTokenAsync(ct);
        return new
        {
            configured = true,
            tokenOk = !string.IsNullOrWhiteSpace(token),
            baseUrl = _opt.BaseUrl,
            message = "Token Hapvida obtido."
        };
    }

    public async Task<HapvidaGraficaUploadResult> UploadAsync(
        string nuRemessa,
        string tpEnvio,
        int tpEspecie,
        string nmOperador,
        Stream arquivo,
        string fileName,
        CancellationToken ct)
    {
        EnsureConfigured();
        var token = await ObterTokenAsync(ct);
        var qs =
            "tpEnvio=" + Uri.EscapeDataString(tpEnvio) +
            "&tpEspecie=" + tpEspecie +
            "&nmOperador=" + Uri.EscapeDataString(nmOperador) +
            "&nuRemessa=" + Uri.EscapeDataString(nuRemessa);
        var url = Combine(_opt.BaseUrl, "/wsnotificacaointegrada/retorno-grafica/upload?" + qs);

        using var content = new MultipartFormDataContent();
        var streamContent = new StreamContent(arquivo);
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        content.Add(streamContent, "file", fileName);

        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        AddAuth(req, token);

        using var res = await _http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        var parsed = TryDeserialize<HapvidaGraficaUploadResult>(body) ?? new HapvidaGraficaUploadResult();
        parsed.HttpStatus = (int)res.StatusCode;
        parsed.Raw = body;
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

    public async Task<HapvidaGraficaStatusResult> GetStatusAsync(string nuRemessa, CancellationToken ct)
    {
        EnsureConfigured();
        var token = await ObterTokenAsync(ct);
        var url = Combine(_opt.BaseUrl, "/wsnotificacaointegrada/retorno-grafica/status/" + Uri.EscapeDataString(nuRemessa));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        AddAuth(req, token);
        using var res = await _http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new InvalidOperationException("GET status Hapvida HTTP " + (int)res.StatusCode + ": " + Truncate(body));

        var parsed = HapvidaGraficaStatusParser.Parse(body, nuRemessa);
        return parsed;
    }

    public async Task<HapvidaGraficaFinalizarResult> FinalizarAsync(string nuRemessa, CancellationToken ct)
    {
        EnsureConfigured();
        var token = await ObterTokenAsync(ct);
        var url = Combine(_opt.BaseUrl, "/wsnotificacaointegrada/retorno-grafica/finalizar/" + Uri.EscapeDataString(nuRemessa));
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(new { nu_remessa = nuRemessa, nuRemessa })
        };
        AddAuth(req, token);
        using var res = await _http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        var parsed = TryDeserialize<HapvidaGraficaFinalizarResult>(body) ?? new HapvidaGraficaFinalizarResult();
        parsed.HttpStatus = (int)res.StatusCode;
        parsed.Raw = body;
        if (string.IsNullOrWhiteSpace(parsed.Mensagem) && !res.IsSuccessStatusCode)
            parsed.Mensagem = "HTTP " + (int)res.StatusCode;
        return parsed;
    }

    public async Task<HapvidaIncluiNotificacaoResult> IncluiNotificacaoAsync(int cdEvento, int nuNotificacao, CancellationToken ct)
    {
        EnsureConfigured();
        var token = await ObterTokenAsync(ct);
        var url = Combine(_opt.BaseUrl, "/wsnotificacaointegrada/grafica/incluiNotificacao");
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(new { cd_evento = cdEvento, nu_notificacao = nuNotificacao })
        };
        AddAuth(req, token);
        using var res = await _http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        var parsed = TryDeserialize<HapvidaIncluiNotificacaoResult>(body) ?? new HapvidaIncluiNotificacaoResult();
        parsed.HttpStatus = (int)res.StatusCode;
        parsed.Raw = body;
        if (string.IsNullOrWhiteSpace(parsed.Mensagem) && !res.IsSuccessStatusCode)
            parsed.Mensagem = "HTTP " + (int)res.StatusCode;
        return parsed;
    }

    private void EnsureConfigured()
    {
        if (!IsConfigured)
            throw new InvalidOperationException("HapvidaGrafica nao configurada. Preencha BaseUrl, SubscriptionKey, ClientId, ClientSecret e Scope.");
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

            var url = Combine(_opt.BaseUrl, _opt.TokenPath);
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = _opt.ClientId,
                    ["client_secret"] = _opt.ClientSecret,
                    ["scope"] = _opt.Scope
                })
            };
            req.Headers.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", _opt.SubscriptionKey);

            using var res = await _http.SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode)
                throw new InvalidOperationException("Falha ao obter token Hapvida HTTP " + (int)res.StatusCode);

            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            var root = doc.RootElement;
            var token = ReadString(root, "access_token");
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("Token Hapvida vazio.");

            var expires = 300;
            if (root.TryGetProperty("expires_in", out var expEl) && expEl.TryGetInt32(out var exp))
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
        req.Headers.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", _opt.SubscriptionKey);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private static string Combine(string baseUrl, string path)
    {
        var b = (baseUrl ?? "").TrimEnd('/');
        var p = path.StartsWith('/') ? path : "/" + path;
        return b + p;
    }

    private static T? TryDeserialize<T>(string body) where T : class
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try { return JsonSerializer.Deserialize<T>(body, JsonOpts); }
        catch { return null; }
    }

    private static string? ReadString(JsonElement root, string name)
    {
        if (root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String)
            return el.GetString();
        return null;
    }

    private static string? ExtractApiMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            foreach (var key in new[] { "mensagem", "message", "error", "detail", "title", "descricao" })
            {
                var v = ReadString(root, key);
                if (!string.IsNullOrWhiteSpace(v)) return v;
            }
        }
        catch { /* ignore */ }
        var trimmed = body.Trim();
        return trimmed.Length > 0 && trimmed.Length <= 400 ? trimmed : null;
    }

    private static string Truncate(string s)
        => string.IsNullOrEmpty(s) || s.Length <= 400 ? s : s[..400];
}

public sealed class HapvidaGraficaUploadResult
{
    public bool Sucesso { get; set; }
    public int? CdRetornoPdf { get; set; }
    public string? Mensagem { get; set; }
    public int HttpStatus { get; set; }
    public string? Raw { get; set; }
}

public sealed class HapvidaGraficaFinalizarResult
{
    [JsonPropertyName("sucesso")]
    public bool Sucesso { get; set; }
    [JsonPropertyName("mensagem")]
    public string? Mensagem { get; set; }
    public int HttpStatus { get; set; }
    public string? Raw { get; set; }
}

public sealed class HapvidaGraficaStatusResult
{
    [JsonPropertyName("nuRemessa")]
    public string? NuRemessa { get; set; }
    [JsonPropertyName("pdfs")]
    public List<HapvidaGraficaPdfStatus> Pdfs { get; set; } = [];
    public string? Raw { get; set; }
}

public sealed class HapvidaGraficaPdfStatus
{
    [JsonPropertyName("cdRetornoPdf")]
    public int? CdRetornoPdf { get; set; }
    [JsonPropertyName("tpEnvio")]
    public string? TpEnvio { get; set; }
    [JsonPropertyName("tpEnvioDesc")]
    public string? TpEnvioDesc { get; set; }
    [JsonPropertyName("tpEspecie")]
    public int TpEspecie { get; set; }
    [JsonPropertyName("tpEspecieDesc")]
    public string? TpEspecieDesc { get; set; }
    [JsonPropertyName("nmArquivoPdf")]
    public string? NmArquivoPdf { get; set; }
    [JsonPropertyName("flStatus")]
    public string? FlStatus { get; set; }
    [JsonPropertyName("flStatusDesc")]
    public string? FlStatusDesc { get; set; }
    [JsonPropertyName("dsMotivoRejeicao")]
    public string? DsMotivoRejeicao { get; set; }
    [JsonPropertyName("dtUpload")]
    public DateTime? DtUpload { get; set; }
    [JsonPropertyName("dtValidacao")]
    public DateTime? DtValidacao { get; set; }
    [JsonPropertyName("dtFinalizacao")]
    public DateTime? DtFinalizacao { get; set; }
}

public sealed class HapvidaIncluiNotificacaoResult
{
    public int HttpStatus { get; set; }
    public string? Mensagem { get; set; }
    public string? Raw { get; set; }
    public bool IsSuccess => HttpStatus >= 200 && HttpStatus < 300;
}
