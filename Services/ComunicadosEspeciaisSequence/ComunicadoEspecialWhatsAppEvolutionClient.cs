using System.Text;
using System.Text.Json;

namespace SendDoc.Api.Services.ComunicadosEspeciaisSequence;

internal static class ComunicadoEspecialWhatsAppEvolutionClient
{
    public static async Task<ComunicadoEvolutionSendResult> SendTextAsync(IConfiguration cfg, string telefone, string body, CancellationToken ct)
    {
        var baseUrl = cfg["Evolution:BaseUrl"]?.TrimEnd('/');
        var apiKey = cfg["Evolution:ApiKey"];
        var instance = cfg["Evolution:Instance"];

        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(instance))
            throw new InvalidOperationException("Evolution API nao configurada.");

        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/message/sendText/{Uri.EscapeDataString(instance)}");
        request.Headers.TryAddWithoutValidation("apikey", apiKey);
        request.Content = new StringContent(JsonSerializer.Serialize(new { number = telefone, text = body }), Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request, ct);
        var content = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Evolution API retornou {(int)response.StatusCode}: {content}");

        return new ComunicadoEvolutionSendResult(TryReadMessageId(content), "sent", content);
    }

    public static async Task<ComunicadoEvolutionSendResult> SendMediaAsync(
        IConfiguration cfg,
        string telefone,
        string mimeType,
        string fileName,
        string base64Media,
        string? caption,
        CancellationToken ct)
    {
        var baseUrl = cfg["Evolution:BaseUrl"]?.TrimEnd('/');
        var apiKey = cfg["Evolution:ApiKey"];
        var instance = cfg["Evolution:Instance"];

        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(instance))
            throw new InvalidOperationException("Evolution API nao configurada.");

        if (string.IsNullOrWhiteSpace(base64Media))
            throw new InvalidOperationException("PDF vazio para envio WhatsApp.");

        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/message/sendMedia/{Uri.EscapeDataString(instance)}");
        request.Headers.TryAddWithoutValidation("apikey", apiKey);
        request.Content = new StringContent(JsonSerializer.Serialize(new
        {
            number = telefone,
            mediatype = "document",
            mimetype = mimeType,
            caption = caption ?? string.Empty,
            media = base64Media,
            fileName
        }), Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request, ct);
        var content = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Evolution API retornou {(int)response.StatusCode}: {content}");

        return new ComunicadoEvolutionSendResult(TryReadMessageId(content), "sent", content);
    }

    private static string? TryReadMessageId(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("key", out var key) && key.TryGetProperty("id", out var id))
                return id.GetString();
            if (doc.RootElement.TryGetProperty("messageId", out var messageId))
                return messageId.GetString();
        }
        catch
        {
            // ignore
        }

        return null;
    }
}
