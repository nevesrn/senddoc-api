using System.Text;
using System.Text.Json;
using Azure.Storage.Blobs;
using Azure.Storage.Files.Shares;
using Dapper;
using Microsoft.Data.SqlClient;
using SendDoc.Api.Services.ComunicadosEspeciaisImport;

namespace SendDoc.Api.Services.ComunicadosEspeciaisSequence;

/// <summary>
/// Pos-ACEITO no SRV-101: le join COMUNICADOS, gera PDF (HTML_PDF) e envia via Evolution.
/// </summary>
public static class ComunicadoEspecialWhatsAppPostConsentSender
{
    public static async Task SendPostConsentAsync(
        SqlConnection conn,
        IConfiguration cfg,
        BlobContainerClient container,
        string joinPrefix,
        long registroId,
        string codigo,
        string telefoneRaw,
        string? nomeOperadora,
        string? xIdMessage,
        CancellationToken ct)
    {
        var telefone = ComunicadoEspecialContactSequence.NormalizeBrazilPhone(telefoneRaw);

        var claimed = await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_WhatsAppFluxo
   SET Step = 'post_consent_processing',
       UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId
   AND ConsentStatus = 'Accepted'
   AND Step = 'accepted';",
            new { RegistroId = registroId },
            cancellationToken: ct));

        if (claimed == 0)
            return;

        try
        {
            var joinPath = $"{joinPrefix.Trim().Trim('/')}/{codigo}.json";
            var joinJson = await DownloadTextAsync(container, joinPath, ct);
            joinJson ??= await ComunicadoEspecialJoinJsonReader.DownloadJoinJsonAsync(cfg, joinPrefix, codigo, ct);
            if (string.IsNullOrWhiteSpace(joinJson))
            {
                await InsertEventAsync(conn, registroId, "whatsapp_json_not_found", null, JsonSerializer.Serialize(new { joinPath }), ct);
                await RevertToAcceptedAsync(conn, registroId, ct);
                return;
            }

            var jsonBytes = Encoding.UTF8.GetBytes(joinJson);
            var emailHtml = ComunicadoEspecialWhatsAppContentHelpers.ExtractEmailHtml(jsonBytes);
            if (string.IsNullOrWhiteSpace(emailHtml))
            {
                await InsertEventAsync(conn, registroId, "whatsapp_json_html_empty", null, JsonSerializer.Serialize(new { joinPath }), ct);
                await RevertToAcceptedAsync(conn, registroId, ct);
                return;
            }

            var pdfHtml = ComunicadoEspecialWhatsAppContentHelpers.ExtractPdfHtml(jsonBytes);
            var htmlPreparedAtRelease = ComunicadoEspecialWhatsAppContentHelpers.JoinHasPreparedPdfHtml(jsonBytes);
            var contentRoot = AppContext.BaseDirectory;
            var webRoot = Path.Combine(contentRoot, "wwwroot");

            var (pdf, diagnostics) = await ComunicadosEspeciaisWhatsAppLetterPdf.TryGeneratePreviewOnlyAsync(
                pdfHtml, codigo, webRoot, contentRoot, cfg, ct, htmlPreparedAtRelease);

            var pdfValid = ComunicadosEspeciaisWhatsAppLetterPdf.IsValidLetterPdf(pdf, out var pdfReason);
            if (!pdfValid || pdf is null)
            {
                var eventType = pdf is { Length: > 0 } ? "whatsapp_letter_pdf_blank" : "whatsapp_letter_pdf_error";
                await InsertEventAsync(conn, registroId, eventType, null,
                    JsonSerializer.Serialize(new { joinPath, pdfBytes = pdf?.Length ?? 0, pdfReason, diagnostics, source = "sequence_worker" }), ct);
                await RevertToAcceptedAsync(conn, registroId, ct);
                return;
            }

            var privacyBody = ComunicadoEspecialWhatsAppContentHelpers.BuildPrivacyMessage(nomeOperadora);
            var privacyResult = await ComunicadoEspecialWhatsAppEvolutionClient.SendTextAsync(cfg, telefone, privacyBody, ct);
            var privacyId = privacyResult.MessageId ?? $"evolution:{Guid.NewGuid():N}";
            await InsertEventAsync(conn, registroId, "whatsapp_privacy_sent", privacyId, privacyResult.RawResponse, ct);

            var text = ComunicadoEspecialWhatsAppContentHelpers.HtmlToWhatsAppText(emailHtml);
            if (!string.IsNullOrWhiteSpace(text))
            {
                var detailBody = ComunicadoEspecialWhatsAppContentHelpers.LimitWhatsAppText(text, 3800);
                var detailResult = await ComunicadoEspecialWhatsAppEvolutionClient.SendTextAsync(cfg, telefone, detailBody, ct);
                var detailId = detailResult.MessageId ?? $"evolution:{Guid.NewGuid():N}";
                await InsertEventAsync(conn, registroId, "whatsapp_details_sent", detailId, detailResult.RawResponse, ct);
            }

            var base64 = Convert.ToBase64String(pdf);
            var fileName = $"{codigo}_carta.pdf";
            var mediaResult = await ComunicadoEspecialWhatsAppEvolutionClient.SendMediaAsync(
                cfg, telefone, "application/pdf", fileName, base64, "Carta do comunicado", ct);
            var mediaId = mediaResult.MessageId ?? $"evolution:{Guid.NewGuid():N}";
            await InsertEventAsync(conn, registroId, "whatsapp_letter_sent", mediaId,
                JsonSerializer.Serialize(new { joinPath, diagnostics, pdfReason, source = "sequence_worker" }), ct);

            await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_WhatsAppFluxo
   SET Step = 'details_sent',
       UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;",
                new { RegistroId = registroId },
                cancellationToken: ct));

            await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_Registro
   SET LastEventAt = SYSUTCDATETIME(),
       UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;",
                new { RegistroId = registroId },
                cancellationToken: ct));
        }
        catch
        {
            await RevertToAcceptedAsync(conn, registroId, ct);
            throw;
        }
    }

    private static async Task RevertToAcceptedAsync(SqlConnection conn, long registroId, CancellationToken ct)
    {
        await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_WhatsAppFluxo
   SET Step = 'accepted',
       UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId
   AND Step = 'post_consent_processing';",
            new { RegistroId = registroId },
            cancellationToken: ct));
    }

    private static async Task InsertEventAsync(
        SqlConnection conn,
        long registroId,
        string eventType,
        string? providerId,
        string? rawJson,
        CancellationToken ct)
    {
        await conn.ExecuteAsync(new CommandDefinition(@"
INSERT INTO dbo.ComunicadoEspecial_Evento (RegistroId, EventType, EventAt, ProviderId, RawJson, CreatedAt)
VALUES (@RegistroId, @EventType, SYSUTCDATETIME(), @ProviderId, @RawJson, SYSUTCDATETIME());",
            new { RegistroId = registroId, EventType = eventType, ProviderId = providerId, RawJson = rawJson },
            cancellationToken: ct));
    }

    private static async Task<string?> DownloadTextAsync(BlobContainerClient container, string blobPath, CancellationToken ct)
    {
        var blob = container.GetBlobClient(blobPath);
        if (!await blob.ExistsAsync(ct))
            return null;

        var response = await blob.DownloadContentAsync(ct);
        return response.Value.Content.ToString();
    }
}
