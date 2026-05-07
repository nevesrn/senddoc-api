using System.Net.Http.Headers;
using System.Text;

namespace SendDoc.Api.Services;

public interface ITwilioWhatsAppService
{
    Task<TwilioSendResult> SendMessageAsync(
        string to,
        string body,
        string? statusCallbackUrl,
        string? mediaUrl,
        CancellationToken cancellationToken);

    Task<TwilioSendResult> SendTemplateAsync(
        string to,
        string contentSid,
        string? contentVariables,
        string? statusCallbackUrl,
        CancellationToken cancellationToken);
}

public sealed class TwilioWhatsAppService : ITwilioWhatsAppService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;

    public TwilioWhatsAppService(IHttpClientFactory httpClientFactory, IConfiguration configuration)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
    }

    public async Task<TwilioSendResult> SendMessageAsync(
        string to,
        string body,
        string? statusCallbackUrl,
        string? mediaUrl,
        CancellationToken cancellationToken)
    {
        var accountSid = _configuration["Twilio:WhatsApp:AccountSid"];
        var authToken = _configuration["Twilio:WhatsApp:AuthToken"];
        var from = NormalizeWhatsAppAddress(_configuration["Twilio:WhatsApp:FromNumber"]);

        if (string.IsNullOrWhiteSpace(accountSid) || string.IsNullOrWhiteSpace(authToken) || string.IsNullOrWhiteSpace(from))
            throw new InvalidOperationException("Twilio WhatsApp não configurado. Verifique AccountSid, AuthToken e FromNumber.");

        var toAddress = NormalizeWhatsAppAddress(to);
        if (string.IsNullOrWhiteSpace(toAddress))
            throw new InvalidOperationException("Número de destino inválido para envio WhatsApp.");

        var client = _httpClientFactory.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.twilio.com/2010-04-01/Accounts/{accountSid}/Messages.json");

        var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{accountSid}:{authToken}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);

        var form = new List<KeyValuePair<string, string>>
        {
            new("To", toAddress),
            new("From", from),
            new("Body", body ?? string.Empty)
        };

        if (!string.IsNullOrWhiteSpace(statusCallbackUrl))
            form.Add(new("StatusCallback", statusCallbackUrl));

        if (!string.IsNullOrWhiteSpace(mediaUrl))
            form.Add(new("MediaUrl", mediaUrl));

        request.Content = new FormUrlEncodedContent(form);

        var response = await client.SendAsync(request, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Twilio retornou {(int)response.StatusCode}: {content}");

        using var doc = System.Text.Json.JsonDocument.Parse(content);
        var root = doc.RootElement;

        return new TwilioSendResult(
            root.TryGetProperty("sid", out var sid) ? sid.GetString() : null,
            root.TryGetProperty("status", out var status) ? status.GetString() : null,
            content);
    }

    public async Task<TwilioSendResult> SendTemplateAsync(
        string to,
        string contentSid,
        string? contentVariables,
        string? statusCallbackUrl,
        CancellationToken cancellationToken)
    {
        var accountSid = _configuration["Twilio:WhatsApp:AccountSid"];
        var authToken = _configuration["Twilio:WhatsApp:AuthToken"];
        var from = NormalizeWhatsAppAddress(_configuration["Twilio:WhatsApp:FromNumber"]);

        if (string.IsNullOrWhiteSpace(accountSid) || string.IsNullOrWhiteSpace(authToken) || string.IsNullOrWhiteSpace(from))
            throw new InvalidOperationException("Twilio WhatsApp não configurado. Verifique AccountSid, AuthToken e FromNumber.");

        if (string.IsNullOrWhiteSpace(contentSid))
            throw new InvalidOperationException("ContentSid é obrigatório para envio de template.");

        var toAddress = NormalizeWhatsAppAddress(to);
        if (string.IsNullOrWhiteSpace(toAddress))
            throw new InvalidOperationException("Número de destino inválido para envio WhatsApp.");

        var client = _httpClientFactory.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.twilio.com/2010-04-01/Accounts/{accountSid}/Messages.json");

        var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{accountSid}:{authToken}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);

        var form = new List<KeyValuePair<string, string>>
        {
            new("To", toAddress),
            new("From", from),
            new("ContentSid", contentSid)
        };

        if (!string.IsNullOrWhiteSpace(statusCallbackUrl))
            form.Add(new("StatusCallback", statusCallbackUrl));

        if (!string.IsNullOrWhiteSpace(contentVariables))
            form.Add(new("ContentVariables", contentVariables));

        request.Content = new FormUrlEncodedContent(form);

        var response = await client.SendAsync(request, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Twilio retornou {(int)response.StatusCode}: {content}");

        using var doc = System.Text.Json.JsonDocument.Parse(content);
        var root = doc.RootElement;

        return new TwilioSendResult(
            root.TryGetProperty("sid", out var sid) ? sid.GetString() : null,
            root.TryGetProperty("status", out var status) ? status.GetString() : null,
            content);
    }

    private static string? NormalizeWhatsAppAddress(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        return trimmed.StartsWith("whatsapp:", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : $"whatsapp:{trimmed}";
    }
}

public sealed record TwilioSendResult(string? Sid, string? Status, string RawResponse);
