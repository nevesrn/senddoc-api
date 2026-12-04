using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;
using SendDoc.Api.Services;
using SendDoc.Api.Services.ComunicadosEspeciaisSequence;

namespace SendDoc.Api.Services.Telegramas;

/// <summary>
/// ACEITO/NAO ACEITO do Telegrama. Nao usa SequenceWorker: envia privacidade + texto da carta (sem PDF).
/// Tambem reconcilia ACEITO ja gravado em WhatsAppMessage quando o webhook do mesmo numero
/// foi consumido primeiro pelo fluxo de Comunicados.
/// </summary>
public sealed class TelegramaWhatsAppInboundService
{
    public const string OperadoraNome = "Hapvida Saúde";

    private readonly string _connectionString;
    private readonly IEvolutionWhatsAppService _evolution;
    private readonly IAzureBlobService _blob;
    private readonly IConfiguration _cfg;

    public TelegramaWhatsAppInboundService(
        IConfiguration configuration,
        IEvolutionWhatsAppService evolution,
        IAzureBlobService blob)
    {
        _cfg = configuration;
        _connectionString = configuration.GetConnectionString("DefaultConnection") ?? "";
        _evolution = evolution;
        _blob = blob;
    }

    public async Task TryHandleAsync(
        string telefone,
        string inboundText,
        string? providerMessageId,
        string rawPayload,
        CancellationToken ct)
    {
        var variants = PhoneVariants(telefone);
        if (variants.Length == 0 || string.IsNullOrWhiteSpace(_connectionString))
            return;

        await using var cn = new SqlConnection(_connectionString);
        var flow = await FindFlowAsync(cn, variants, ct);
        if (flow is null)
            return;

        var normalized = NormalizeConsent(inboundText);
        await InsertEventAsync(cn, flow.RegistroId, "whatsapp_inbound", providerMessageId, rawPayload, ct);

        if (normalized == "rejected")
        {
            await MarkRejectedAsync(cn, flow.RegistroId, ct);
            var rejectBody = "Entendido. Nao enviaremos os detalhes deste telegrama por WhatsApp. Obrigado pelo retorno.";
            var reject = await _evolution.SendTextAsync(telefone, rejectBody, ct);
            await InsertEventAsync(cn, flow.RegistroId, "whatsapp_rejected", reject.MessageId, reject.RawResponse, ct);
            return;
        }

        if (normalized != "accepted")
        {
            var promptBody = "Para continuar, responda ACEITO. Se nao autorizar o envio por WhatsApp, responda NAO ACEITO.";
            var prompt = await _evolution.SendTextAsync(telefone, promptBody, ct);
            await InsertEventAsync(cn, flow.RegistroId, "whatsapp_consent_prompt", prompt.MessageId, prompt.RawResponse, ct);
            return;
        }

        await CompleteAcceptedAsync(cn, flow, telefone, ct);
    }

    public async Task<int> ReconcilePendingAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
            return 0;

        await using var cn = new SqlConnection(_connectionString);
        IReadOnlyList<FlowRow> pending;
        try
        {
            pending = (await cn.QueryAsync<FlowRow>(new CommandDefinition(@"
SELECT TOP 10
    f.RegistroId,
    f.ConsentStatus,
    f.Step,
    r.Codigo,
    r.JoinPath,
    c.HtmlSnapshot,
    f.TelefoneWhatsapp,
    r.Whatsapp1,
    r.Whatsapp2,
    f.CreatedAt
FROM dbo.Telegrama_WhatsAppFluxo f
JOIN dbo.Telegrama_Registro r ON r.RegistroId = f.RegistroId
LEFT JOIN dbo.Telegrama_Carta c ON c.CartaId = r.CartaId
WHERE f.ConsentStatus IN ('Pending', 'Accepted')
  AND ISNULL(f.Step, '') IN ('consent_requested', 'accepted')
ORDER BY COALESCE(f.UpdatedAt, f.CreatedAt) ASC;",
                cancellationToken: ct))).ToList();
        }
        catch (SqlException ex) when (ex.Number is 208 or 4060)
        {
            return 0;
        }

        var sent = 0;
        foreach (var flow in pending)
        {
            ct.ThrowIfCancellationRequested();
            var phone = FirstPhone(flow.TelefoneWhatsapp, flow.Whatsapp1, flow.Whatsapp2);
            if (string.IsNullOrWhiteSpace(phone))
                continue;

            var inbound = await FindInboundAceitoAsync(cn, phone, flow.CreatedAt, ct);
            if (inbound is null)
                continue;

            await InsertEventAsync(
                cn,
                flow.RegistroId,
                "whatsapp_inbound_reconciled",
                inbound.ProviderMessageSid,
                JsonSerializer.Serialize(new { source = "whatsapp_message", status = inbound.ProviderStatus }),
                ct);

            await CompleteAcceptedAsync(cn, flow, phone, ct);
            sent++;
        }

        return sent;
    }

    private async Task CompleteAcceptedAsync(SqlConnection cn, FlowRow flow, string telefone, CancellationToken ct)
    {
        if (string.Equals(flow.Step, "details_sent", StringComparison.OrdinalIgnoreCase))
            return;

        var claimed = await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Telegrama_WhatsAppFluxo
   SET ConsentStatus = 'Accepted',
       Step = 'accepted',
       AcceptedAt = COALESCE(AcceptedAt, SYSUTCDATETIME()),
       UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId
   AND ConsentStatus IN ('Pending', 'Accepted')
   AND ISNULL(Step, '') <> 'details_sent';",
            new { flow.RegistroId },
            cancellationToken: ct));

        if (claimed == 0)
            return;

        await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Telegrama_Registro
   SET Status = 'WhatsAppAccepted', LastEventAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;",
            new { flow.RegistroId },
            cancellationToken: ct));

        var privacyBody = ComunicadoEspecialWhatsAppContentHelpers.BuildPrivacyMessage(OperadoraNome);
        var privacy = await _evolution.SendTextAsync(telefone, privacyBody, ct);
        await InsertEventAsync(cn, flow.RegistroId, "whatsapp_privacy_sent", privacy.MessageId, privacy.RawResponse, ct);

        var html = flow.HtmlSnapshot;
        if (string.IsNullOrWhiteSpace(html))
            html = await TryReadJoinHtmlAsync(flow.JoinPath, flow.Codigo, ct);

        var text = ComunicadoEspecialWhatsAppContentHelpers.HtmlToWhatsAppText(html ?? "");
        if (!string.IsNullOrWhiteSpace(text))
        {
            var detailBody = LimitLetterText(text, 3800);
            var detail = await _evolution.SendTextAsync(telefone, detailBody, ct);
            await InsertEventAsync(cn, flow.RegistroId, "whatsapp_details_sent", detail.MessageId, detail.RawResponse, ct);
        }
        else
        {
            await InsertEventAsync(
                cn,
                flow.RegistroId,
                "whatsapp_json_html_empty",
                null,
                JsonSerializer.Serialize(new { flow.Codigo, flow.JoinPath }),
                ct);
        }

        await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Telegrama_WhatsAppFluxo
   SET Step = 'details_sent', UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;",
            new { flow.RegistroId },
            cancellationToken: ct));
    }

    private static async Task<FlowRow?> FindFlowAsync(SqlConnection cn, string[] variants, CancellationToken ct)
    {
        try
        {
            return await cn.QueryFirstOrDefaultAsync<FlowRow>(new CommandDefinition(@"
SELECT TOP 1
    f.RegistroId,
    f.ConsentStatus,
    f.Step,
    r.Codigo,
    r.JoinPath,
    c.HtmlSnapshot,
    f.TelefoneWhatsapp,
    r.Whatsapp1,
    r.Whatsapp2,
    f.CreatedAt
FROM dbo.Telegrama_WhatsAppFluxo f
JOIN dbo.Telegrama_Registro r ON r.RegistroId = f.RegistroId
LEFT JOIN dbo.Telegrama_Carta c ON c.CartaId = r.CartaId
WHERE f.ConsentStatus IN ('Pending', 'Accepted')
  AND (
        f.TelefoneWhatsapp IN @Telefones
     OR r.Whatsapp1 IN @Telefones
     OR r.Whatsapp2 IN @Telefones
  )
ORDER BY
    CASE WHEN f.ConsentStatus = 'Pending' THEN 0 ELSE 1 END,
    COALESCE(f.UpdatedAt, f.CreatedAt) DESC;",
                new { Telefones = variants },
                cancellationToken: ct));
        }
        catch (SqlException ex) when (ex.Number is 208 or 4060)
        {
            return null;
        }
    }

    private static async Task<InboundAceitoRow?> FindInboundAceitoAsync(
        SqlConnection cn,
        string phone,
        DateTime createdAt,
        CancellationToken ct)
    {
        var variants = PhoneVariants(phone);
        if (variants.Length == 0)
            return null;

        var rows = await cn.QueryAsync<InboundAceitoRow>(new CommandDefinition(@"
SELECT TOP 20
    ProviderMessageSid,
    ProviderStatus,
    Body,
    FromPhoneNumber,
    CreatedAtUtc
FROM dbo.WhatsAppMessage WITH (NOLOCK)
WHERE CreatedAtUtc >= DATEADD(minute, -5, @CreatedAt)
  AND (
        ProviderStatus LIKE '%upsert%'
     OR Direction LIKE '%inbound%'
     OR Direction = 'evolution_webhook'
  )
ORDER BY CreatedAtUtc DESC;",
            new { CreatedAt = createdAt },
            cancellationToken: ct));

        foreach (var row in rows)
        {
            if (NormalizeConsent(row.Body ?? "") != "accepted")
                continue;
            if ((row.Body ?? "").Length > 40)
                continue;
            if (!PhoneVariants(row.FromPhoneNumber).Intersect(variants, StringComparer.Ordinal).Any())
                continue;
            if (string.Equals(row.ProviderStatus, "send.message", StringComparison.OrdinalIgnoreCase))
                continue;
            return row;
        }

        return null;
    }

    private static async Task MarkRejectedAsync(SqlConnection cn, long registroId, CancellationToken ct)
    {
        await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Telegrama_WhatsAppFluxo
   SET ConsentStatus = 'Rejected',
       Step = 'rejected',
       RejectedAt = SYSUTCDATETIME(),
       UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;

UPDATE dbo.Telegrama_Registro
   SET Status = 'WhatsAppRejected', LastEventAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;",
            new { RegistroId = registroId },
            cancellationToken: ct));
    }

    private async Task<string?> TryReadJoinHtmlAsync(string? joinPath, string codigo, CancellationToken ct)
    {
        var candidates = CertificateStoragePaths.BuildTelegramaJsonCandidates(codigo, _cfg);
        if (!string.IsNullOrWhiteSpace(joinPath))
            candidates.Insert(0, joinPath.Replace('\\', '/').TrimStart('/'));

        foreach (var path in candidates)
        {
            await using var stream = await _blob.TryDownloadAsync(path, ct);
            if (stream is null)
                continue;
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, ct);
            var html = ComunicadoEspecialWhatsAppContentHelpers.ExtractEmailHtml(ms.ToArray());
            if (!string.IsNullOrWhiteSpace(html))
                return html;
        }

        return null;
    }

    private static async Task InsertEventAsync(
        SqlConnection cn,
        long registroId,
        string eventType,
        string? providerId,
        string? rawJson,
        CancellationToken ct)
    {
        await cn.ExecuteAsync(new CommandDefinition(@"
INSERT INTO dbo.Telegrama_Evento (RegistroId, EventType, ProviderId, RawJson)
VALUES (@RegistroId, @EventType, @ProviderId, @RawJson);",
            new
            {
                RegistroId = registroId,
                EventType = eventType,
                ProviderId = providerId,
                RawJson = rawJson
            },
            cancellationToken: ct));
    }

    private static string LimitLetterText(string text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length <= maxLength)
            return text;
        return text[..Math.Max(0, maxLength - 40)].Trim() + "\n\nMensagem resumida.";
    }

    private static string? FirstPhone(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    internal static string NormalizeConsent(string text)
    {
        var normalized = RemoveDiacritics(text).Trim().ToUpperInvariant();
        normalized = normalized.Replace("_", " ").Replace("-", " ");
        normalized = Regex.Replace(normalized, @"\s+", " ");

        if (normalized.Contains("NAO ACEITO", StringComparison.Ordinal) ||
            normalized.Contains("N ACEITO", StringComparison.Ordinal) ||
            normalized.Contains("RECUSO", StringComparison.Ordinal) ||
            normalized.Contains("NAO AUTORIZO", StringComparison.Ordinal))
            return "rejected";

        if (normalized.Contains("ACEITO", StringComparison.Ordinal) ||
            normalized.Contains("AUTORIZO", StringComparison.Ordinal) ||
            normalized == "SIM")
            return "accepted";

        return "unknown";
    }

    private static string RemoveDiacritics(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;
        var normalized = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);
        foreach (var ch in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                sb.Append(ch);
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    internal static string[] PhoneVariants(string? telefone)
    {
        var digits = new string((telefone ?? "").Where(char.IsDigit).ToArray());
        if (digits.Length < 10)
            return Array.Empty<string>();
        if (!digits.StartsWith("55", StringComparison.Ordinal))
            digits = "55" + digits;

        var variants = new HashSet<string>(StringComparer.Ordinal) { digits };
        if (digits.StartsWith("55", StringComparison.Ordinal))
        {
            if (digits.Length == 13)
                variants.Add(digits.Remove(4, 1));
            else if (digits.Length == 12)
                variants.Add(digits.Insert(4, "9"));
        }
        return variants.ToArray();
    }

    private sealed class FlowRow
    {
        public long RegistroId { get; set; }
        public string? ConsentStatus { get; set; }
        public string? Step { get; set; }
        public string Codigo { get; set; } = "";
        public string? JoinPath { get; set; }
        public string? HtmlSnapshot { get; set; }
        public string? TelefoneWhatsapp { get; set; }
        public string? Whatsapp1 { get; set; }
        public string? Whatsapp2 { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    private sealed class InboundAceitoRow
    {
        public string? ProviderMessageSid { get; set; }
        public string? ProviderStatus { get; set; }
        public string? Body { get; set; }
        public string? FromPhoneNumber { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }
}
