using System.Text;
using System.Text.Json;

namespace SendDoc.Api.Services;

public interface IEvolutionWhatsAppService
{
    Task<EvolutionSendResult> SendTextAsync(string to, string body, CancellationToken cancellationToken);
    Task<EvolutionSendResult> SendButtonsAsync(string to, string title, string? description, string? footer, IReadOnlyList<EvolutionButton> buttons, CancellationToken cancellationToken);
    Task<EvolutionSendResult> SendListAsync(string to, string title, string? description, string buttonText, string? footer, IReadOnlyList<EvolutionListOption> options, CancellationToken cancellationToken);
    Task<EvolutionSendResult> SendPollAsync(string to, string name, IReadOnlyList<string> values, CancellationToken cancellationToken);
    Task<EvolutionSendResult> SendMediaAsync(string to, string mediaType, string mimeType, string fileName, string base64Media, string? caption, CancellationToken cancellationToken);
}

public sealed class EvolutionWhatsAppService : IEvolutionWhatsAppService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;

    public EvolutionWhatsAppService(IHttpClientFactory httpClientFactory, IConfiguration configuration)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
    }

    public async Task<EvolutionSendResult> SendTextAsync(string to, string body, CancellationToken cancellationToken)
    {
        var baseUrl = _configuration["Evolution:BaseUrl"]?.TrimEnd('/');
        var apiKey = _configuration["Evolution:ApiKey"];
        var instance = _configuration["Evolution:Instance"];

        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(instance))
            throw new InvalidOperationException("Evolution API nao configurada. Verifique BaseUrl, ApiKey e Instance.");

        var number = NormalizeBrazilPhone(to);
        if (string.IsNullOrWhiteSpace(number))
            throw new InvalidOperationException("Numero de destino invalido para envio WhatsApp.");

        var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/message/sendText/{Uri.EscapeDataString(instance)}");
        request.Headers.TryAddWithoutValidation("apikey", apiKey);

        var payload = JsonSerializer.Serialize(new
        {
            number,
            text = body ?? string.Empty
        });
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        var client = _httpClientFactory.CreateClient();
        var response = await client.SendAsync(request, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Evolution API retornou {(int)response.StatusCode}: {content}");

        var messageId = TryReadMessageId(content);
        return new EvolutionSendResult(messageId, "sent", content);
    }

    public async Task<EvolutionSendResult> SendMediaAsync(string to, string mediaType, string mimeType, string fileName, string base64Media, string? caption, CancellationToken cancellationToken)
    {
        var baseUrl = _configuration["Evolution:BaseUrl"]?.TrimEnd('/');
        var apiKey = _configuration["Evolution:ApiKey"];
        var instance = _configuration["Evolution:Instance"];

        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(instance))
            throw new InvalidOperationException("Evolution API nao configurada. Verifique BaseUrl, ApiKey e Instance.");

        var number = NormalizeBrazilPhone(to);
        if (string.IsNullOrWhiteSpace(number))
            throw new InvalidOperationException("Numero de destino invalido para envio WhatsApp.");

        if (string.IsNullOrWhiteSpace(base64Media))
            throw new InvalidOperationException("Midia vazia para envio WhatsApp.");

        var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/message/sendMedia/{Uri.EscapeDataString(instance)}");
        request.Headers.TryAddWithoutValidation("apikey", apiKey);

        var payload = JsonSerializer.Serialize(new
        {
            number,
            mediatype = mediaType,
            mimetype = mimeType,
            caption = caption ?? string.Empty,
            media = base64Media,
            fileName
        });
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        var client = _httpClientFactory.CreateClient();
        var response = await client.SendAsync(request, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Evolution API retornou {(int)response.StatusCode}: {content}");

        var messageId = TryReadMessageId(content);
        return new EvolutionSendResult(messageId, "sent", content);
    }

    public async Task<EvolutionSendResult> SendButtonsAsync(string to, string title, string? description, string? footer, IReadOnlyList<EvolutionButton> buttons, CancellationToken cancellationToken)
    {
        var baseUrl = _configuration["Evolution:BaseUrl"]?.TrimEnd('/');
        var apiKey = _configuration["Evolution:ApiKey"];
        var instance = _configuration["Evolution:Instance"];

        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(instance))
            throw new InvalidOperationException("Evolution API nao configurada. Verifique BaseUrl, ApiKey e Instance.");

        var number = NormalizeBrazilPhone(to);
        if (string.IsNullOrWhiteSpace(number))
            throw new InvalidOperationException("Numero de destino invalido para envio WhatsApp.");

        if (buttons is null || buttons.Count == 0)
            throw new InvalidOperationException("Informe ao menos um botao para envio WhatsApp.");

        var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/message/sendButtons/{Uri.EscapeDataString(instance)}");
        request.Headers.TryAddWithoutValidation("apikey", apiKey);

        var payload = JsonSerializer.Serialize(new
        {
            number,
            title,
            description = description ?? string.Empty,
            footer = footer ?? string.Empty,
            buttons = buttons.Select(x => new
            {
                type = "reply",
                displayText = x.DisplayText,
                id = x.Id
            }).ToArray()
        });
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        var client = _httpClientFactory.CreateClient();
        var response = await client.SendAsync(request, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Evolution API retornou {(int)response.StatusCode}: {content}");

        var messageId = TryReadMessageId(content);
        return new EvolutionSendResult(messageId, "sent", content);
    }

    public async Task<EvolutionSendResult> SendListAsync(string to, string title, string? description, string buttonText, string? footer, IReadOnlyList<EvolutionListOption> options, CancellationToken cancellationToken)
    {
        var baseUrl = _configuration["Evolution:BaseUrl"]?.TrimEnd('/');
        var apiKey = _configuration["Evolution:ApiKey"];
        var instance = _configuration["Evolution:Instance"];

        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(instance))
            throw new InvalidOperationException("Evolution API nao configurada. Verifique BaseUrl, ApiKey e Instance.");

        var number = NormalizeBrazilPhone(to);
        if (string.IsNullOrWhiteSpace(number))
            throw new InvalidOperationException("Numero de destino invalido para envio WhatsApp.");

        if (options is null || options.Count == 0)
            throw new InvalidOperationException("Informe ao menos uma opcao para envio WhatsApp.");

        var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/message/sendList/{Uri.EscapeDataString(instance)}");
        request.Headers.TryAddWithoutValidation("apikey", apiKey);

        var payload = JsonSerializer.Serialize(new
        {
            number,
            title,
            description = description ?? string.Empty,
            buttonText,
            footerText = footer ?? string.Empty,
            sections = new[]
            {
                new
                {
                    title = "Escolha uma opcao",
                    rows = options.Select(x => new
                    {
                        title = x.Title,
                        description = x.Description ?? string.Empty,
                        rowId = x.Id
                    }).ToArray()
                }
            }
        });
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        var client = _httpClientFactory.CreateClient();
        var response = await client.SendAsync(request, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Evolution API retornou {(int)response.StatusCode}: {content}");

        var messageId = TryReadMessageId(content);
        return new EvolutionSendResult(messageId, "sent", content);
    }

    public async Task<EvolutionSendResult> SendPollAsync(string to, string name, IReadOnlyList<string> values, CancellationToken cancellationToken)
    {
        var baseUrl = _configuration["Evolution:BaseUrl"]?.TrimEnd('/');
        var apiKey = _configuration["Evolution:ApiKey"];
        var instance = _configuration["Evolution:Instance"];

        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(instance))
            throw new InvalidOperationException("Evolution API nao configurada. Verifique BaseUrl, ApiKey e Instance.");

        var number = NormalizeBrazilPhone(to);
        if (string.IsNullOrWhiteSpace(number))
            throw new InvalidOperationException("Numero de destino invalido para envio WhatsApp.");

        if (values is null || values.Count == 0)
            throw new InvalidOperationException("Informe ao menos uma opcao para envio WhatsApp.");

        var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/message/sendPoll/{Uri.EscapeDataString(instance)}");
        request.Headers.TryAddWithoutValidation("apikey", apiKey);

        var payload = JsonSerializer.Serialize(new
        {
            number,
            name,
            selectableCount = 1,
            values = values.ToArray()
        });
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        var client = _httpClientFactory.CreateClient();
        var response = await client.SendAsync(request, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Evolution API retornou {(int)response.StatusCode}: {content}");

        var messageId = TryReadMessageId(content);
        return new EvolutionSendResult(messageId, "sent", content);
    }

    private static string? NormalizeBrazilPhone(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var digits = new string(value.Where(char.IsDigit).ToArray());
        if (digits.Length < 10)
            return null;

        return digits.StartsWith("55", StringComparison.Ordinal) ? digits : "55" + digits;
    }

    private static string? TryReadMessageId(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("key", out var key) && key.TryGetProperty("id", out var keyId))
                return keyId.GetString();

            if (root.TryGetProperty("message", out var message) &&
                message.TryGetProperty("key", out var messageKey) &&
                messageKey.TryGetProperty("id", out var messageKeyId))
                return messageKeyId.GetString();

            if (root.TryGetProperty("id", out var id))
                return id.GetString();
        }
        catch
        {
            return null;
        }

        return null;
    }
}

public sealed record EvolutionSendResult(string? MessageId, string Status, string RawResponse);
public sealed record EvolutionButton(string Id, string DisplayText);
public sealed record EvolutionListOption(string Id, string Title, string? Description = null);
