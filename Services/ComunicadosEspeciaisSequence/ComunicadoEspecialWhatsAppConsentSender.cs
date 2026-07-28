using System.Globalization;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace SendDoc.Api.Services.ComunicadosEspeciaisSequence;

/// <summary>Paridade com WhatsAppEnvioMonitor.StartWhatsAppFlowAsync — pedido de consentimento.</summary>
public static class ComunicadoEspecialWhatsAppConsentSender
{
    public static async Task SendConsentAsync(
        SqlConnection conn,
        IConfiguration cfg,
        long registroId,
        string codigo,
        string telefoneRaw,
        string? nomeOperadora,
        string? xIdMessage,
        CancellationToken ct)
    {
        var telefone = ComunicadoEspecialContactSequence.NormalizeBrazilPhone(telefoneRaw);
        var body = BuildConsentMessage(nomeOperadora);
        var sendResult = await SendEvolutionTextAsync(cfg, telefone, body, ct);
        var providerId = !string.IsNullOrWhiteSpace(sendResult.MessageId)
            ? sendResult.MessageId
            : $"evolution:{Guid.NewGuid():N}";

        await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_Registro
   SET TelefoneWhatsapp = @TelefoneWhatsapp,
       Status = 'WhatsAppPending',
       LastEventAt = SYSUTCDATETIME(),
       UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;

IF EXISTS (SELECT 1 FROM dbo.ComunicadoEspecial_WhatsAppFluxo WHERE RegistroId = @RegistroId)
BEGIN
    UPDATE dbo.ComunicadoEspecial_WhatsAppFluxo
       SET TelefoneWhatsapp = @TelefoneWhatsapp,
           ConsentStatus = 'Pending',
           Step = 'consent_requested',
           LastProviderId = @ProviderId,
           AcceptedAt = NULL,
           RejectedAt = NULL,
           UpdatedAt = SYSUTCDATETIME()
     WHERE RegistroId = @RegistroId;
END
ELSE
BEGIN
    INSERT INTO dbo.ComunicadoEspecial_WhatsAppFluxo
        (RegistroId, TelefoneWhatsapp, ConsentStatus, Step, LastProviderId, CreatedAt, UpdatedAt)
    VALUES
        (@RegistroId, @TelefoneWhatsapp, 'Pending', 'consent_requested', @ProviderId, SYSUTCDATETIME(), SYSUTCDATETIME());
END

INSERT INTO dbo.ComunicadoEspecial_Evento (RegistroId, EventType, EventAt, ProviderId, RawJson, CreatedAt)
VALUES (@RegistroId, 'whatsapp_consent_requested', SYSUTCDATETIME(), @ProviderId, @RawResponse, SYSUTCDATETIME());",
            new
            {
                RegistroId = registroId,
                TelefoneWhatsapp = telefone,
                ProviderId = providerId,
                RawResponse = sendResult.RawResponse
            },
            cancellationToken: ct));
    }

    public static string BuildConsentMessage(string? nomeOperadora)
    {
        var operadora = string.IsNullOrWhiteSpace(nomeOperadora) ? "Hapvida" : nomeOperadora.Trim();
        return $@"Ola!

A {operadora} tem um comunicado importante para voce.

Para que possamos dar continuidade e compartilhar os detalhes, por favor, responda a esta mensagem com ACEITO, autorizando o envio das informacoes.

Se nao autorizar, responda NAO ACEITO.

Ficamos no aguardo!";
    }

    private static async Task<ComunicadoEvolutionSendResult> SendEvolutionTextAsync(IConfiguration cfg, string telefone, string body, CancellationToken ct)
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
