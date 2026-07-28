using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

public sealed record ComunicadosEspeciaisStampedJson(string UpdatedJson, string StampJson);

public sealed class ComunicadosEspeciaisSerproStamper
{
    private readonly string _basicAuth;
    private readonly string _certPath;
    private readonly string _certPassword;
    private readonly TimeSpan _requestTimeout;
    private readonly int _requestRetries;
    private string? _tokenJson;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private X509Certificate2? _clientCertificate;

    public ComunicadosEspeciaisSerproStamper(IConfiguration configuration, IWebHostEnvironment env)
    {
        var section = configuration.GetSection("Serpro");
        _basicAuth = NormalizeBasicAuth(First(section["BasicAuth"], Environment.GetEnvironmentVariable("SERPRO_BASIC_AUTH")) ?? "");
        var certPathCfg = First(section["CertPath"], Environment.GetEnvironmentVariable("TIMESTAMP_CERT_PATH")) ?? "";
        _certPassword = First(section["CertPassword"], Environment.GetEnvironmentVariable("TIMESTAMP_CERT_PASSWORD")) ?? "";
        _requestTimeout = TimeSpan.FromSeconds(ReadPositive(section["TimeoutSeconds"], Environment.GetEnvironmentVariable("SERPRO_TIMEOUT_SECONDS"), 180));
        _requestRetries = ReadPositive(section["Retries"], Environment.GetEnvironmentVariable("SERPRO_RETRIES"), 3);

        var webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
        var certPath = ResolveCertPath(certPathCfg, env.ContentRootPath, webRoot);
        _certPath = certPath;

        IsConfigured = !string.IsNullOrWhiteSpace(_basicAuth)
            && !string.IsNullOrWhiteSpace(_certPath)
            && !string.IsNullOrWhiteSpace(_certPassword)
            && File.Exists(_certPath);

        if (!string.IsNullOrWhiteSpace(_certPath) && !File.Exists(_certPath))
        {
            Console.Error.WriteLine($"[Serpro] Certificado nao encontrado em: {_certPath}");
        }
        else if (IsConfigured)
        {
            Console.Error.WriteLine($"[Serpro] Certificado configurado em: {_certPath}");
        }
    }

    public bool IsConfigured { get; }

    public string ResolvedCertPath => _certPath;

    public async Task<ComunicadosEspeciaisStampedJson> StampAsync(string notificationJson, CancellationToken ct)
    {
        if (!IsConfigured)
            throw new InvalidOperationException(
                "Configure Serpro:BasicAuth, Serpro:CertPath e Serpro:CertPassword (ou variaveis SERPRO_BASIC_AUTH, TIMESTAMP_CERT_PATH, TIMESTAMP_CERT_PASSWORD) e garanta que o arquivo .pfx existe.");
        await _gate.WaitAsync(ct);
        try
        {
            var root = JsonNode.Parse(notificationJson)?.AsObject()
                ?? throw new InvalidOperationException("JSON de notificacao invalido.");
            var html = root["personalizations"]?[0]?["dynamic_template_data"]?["HTML"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(html))
                throw new InvalidOperationException("Campo HTML nao encontrado no JSON de notificacao.");

            var stampJson = await RequestStampAsync(html, ct);
            var stampRoot = JsonNode.Parse(stampJson)?.AsObject();
            var hash = stampRoot?["hash"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(hash))
                throw new InvalidOperationException("Resposta do Serpro sem hash.");

            var updated = notificationJson.Replace("{{carimbo}}", hash, StringComparison.OrdinalIgnoreCase);
            return new ComunicadosEspeciaisStampedJson(updated, stampJson);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string> RequestStampAsync(string html, CancellationToken ct)
    {
        using var sha256 = SHA256.Create();
        var hashBase64 = Convert.ToBase64String(sha256.ComputeHash(Encoding.UTF8.GetBytes(html)));
        (bool success, int statusCode, string? reason, string body) result = default;

        for (var attempt = 1; attempt <= _requestRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var token = await GetTokenAsync(ct);
            result = await SendStampRequestAsync(hashBase64, token, ct);
            if (result.success)
                return result.body;

            if (result.statusCode is 401 or 403)
                ClearToken();

            if (!IsTransientSerproError(result.statusCode) || attempt == _requestRetries)
                break;

            await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
        }

        throw new InvalidOperationException($"Erro Serpro timestamp: {result.statusCode} {result.reason} {result.body}");
    }

    private async Task<(bool Success, int StatusCode, string? Reason, string Body)> SendStampRequestAsync(
        string hashBase64,
        string token,
        CancellationToken ct)
    {
        try
        {
            using var handler = new HttpClientHandler();
            handler.ClientCertificates.Add(LoadClientCertificate());
            using var client = new HttpClient(handler)
            {
                BaseAddress = new Uri("https://gateway.apiserpro.serpro.gov.br"),
                Timeout = _requestTimeout
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, "/apitimestamp/v1/decoded-stamps");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = new StringContent(JsonSerializer.Serialize(new { hash = hashBase64 }), Encoding.UTF8, "application/json");

            using var response = await client.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            return (response.IsSuccessStatusCode, (int)response.StatusCode, response.ReasonPhrase, body);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            return (false, 408, "Timeout", ex.Message);
        }
        catch (HttpRequestException ex)
        {
            return (false, 503, "HttpRequestException", ex.Message);
        }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_tokenJson) && DateTimeOffset.Now < _tokenExpiresAt)
        {
            var cached = JsonNode.Parse(_tokenJson)?["access_token"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(cached))
                return cached;
        }

        using var client = new HttpClient
        {
            BaseAddress = new Uri("https://gateway.apiserpro.serpro.gov.br"),
            Timeout = _requestTimeout
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/token");
        request.Headers.TryAddWithoutValidation("Authorization", "Basic " + _basicAuth);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials" });

        using var response = await client.SendAsync(request, ct);
        _tokenJson = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Erro Serpro token: {(int)response.StatusCode} {response.ReasonPhrase} {_tokenJson}");

        var tokenRoot = JsonNode.Parse(_tokenJson)?.AsObject()
            ?? throw new InvalidOperationException("Token Serpro invalido.");
        var expiresIn = tokenRoot["expires_in"]?.GetValue<int>() ?? 300;
        _tokenExpiresAt = DateTimeOffset.Now.AddSeconds(Math.Max(30, expiresIn - 60));

        return tokenRoot["access_token"]?.GetValue<string>()
            ?? throw new InvalidOperationException("Token Serpro sem access_token.");
    }

    private void ClearToken()
    {
        _tokenJson = null;
        _tokenExpiresAt = DateTimeOffset.MinValue;
    }

    private static bool IsTransientSerproError(int statusCode) => statusCode is 408 or 429 or 500 or 502 or 503 or 504;

    private X509Certificate2 LoadClientCertificate()
    {
        if (_clientCertificate is not null)
            return _clientCertificate;

        try
        {
            _clientCertificate = X509CertificateLoader.LoadPkcs12FromFile(
                _certPath,
                _certPassword,
                X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.EphemeralKeySet);
            Console.Error.WriteLine($"[Serpro] Certificado carregado para carimbo: {_certPath}");
            return _clientCertificate;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Falha ao carregar certificado Serpro em '{_certPath}': {ex.Message}", ex);
        }
    }

    private static string ResolveCertPath(string certPathCfg, string contentRoot, string webRoot)
    {
        if (string.IsNullOrWhiteSpace(certPathCfg))
            return TryFindDefaultCert(webRoot) ?? "";

        var normalized = certPathCfg.Replace('/', Path.DirectorySeparatorChar).Trim();
        string resolved;
        if (Path.IsPathRooted(normalized))
            resolved = normalized;
        else if (normalized.StartsWith("wwwroot" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            resolved = Path.GetFullPath(Path.Combine(contentRoot, normalized));
        else if (normalized.StartsWith("certs" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(normalized, "certs", StringComparison.OrdinalIgnoreCase))
            resolved = Path.GetFullPath(Path.Combine(webRoot, normalized));
        else
            resolved = Path.GetFullPath(Path.Combine(contentRoot, normalized));

        if (Directory.Exists(resolved))
        {
            var fromDir = TryFindDefaultCert(resolved);
            if (!string.IsNullOrWhiteSpace(fromDir))
                return fromDir;
        }

        return resolved;
    }

    private static string? TryFindDefaultCert(string dirOrWebRoot)
    {
        var certsDir = string.Equals(Path.GetFileName(dirOrWebRoot), "certs", StringComparison.OrdinalIgnoreCase)
            ? dirOrWebRoot
            : Path.Combine(dirOrWebRoot, "certs");
        if (!Directory.Exists(certsDir))
            return null;

        var files = Directory.GetFiles(certsDir, "*.pfx");
        return files.Length == 1 ? files[0] : files.FirstOrDefault();
    }

    private static string NormalizeBasicAuth(string value)
    {
        var normalized = value.Trim();
        if (normalized.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[6..].Trim();
        return normalized;
    }

    private static string? First(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private static int ReadPositive(string? config, string? env, int fallback) =>
        int.TryParse(First(config, env), out var parsed) && parsed > 0 ? parsed : fallback;
}
