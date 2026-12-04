using System.Net;
using System.Text;
using Dapper;
using Microsoft.Data.SqlClient;
using SendGrid;
using SendGrid.Helpers.Mail;

namespace SendDoc.Api.Services;

/// <summary>
/// Um e-mail por dia as 20h (Brasilia) com login, busca, certificado, Hapvida e telegrama/comunicados.
/// </summary>
public sealed class PortalDailyDigestHostedService(
    IConfiguration cfg,
    PortalUserEventLogger events,
    ILogger<PortalDailyDigestHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan Brasilia = TimeSpan.FromHours(-3);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!cfg.GetValue("PortalDigest:Enabled", true))
        {
            logger.LogInformation("PortalDailyDigest desabilitado (PortalDigest:Enabled=false).");
            return;
        }

        logger.LogInformation("PortalDailyDigest iniciado. Envio diario as {Hour}h Brasilia.", HourLocal());

        while (!stoppingToken.IsCancellationRequested)
        {
            var nowLocal = DateTime.UtcNow + Brasilia;
            var todayKey = nowLocal.ToString("yyyyMMdd");
            var target = nowLocal.Date.AddHours(HourLocal());

            if (nowLocal < target)
            {
                var wait = target - nowLocal;
                logger.LogInformation("PortalDailyDigest: proximo envio em {Wait}.", wait);
                try
                {
                    await Task.Delay(wait, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }

                continue;
            }

            var sent = await TrySendAsync(todayKey, stoppingToken);
            if (!sent)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(10), stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }

                continue;
            }

            var tomorrow = nowLocal.Date.AddDays(1).AddHours(HourLocal());
            var untilTomorrow = tomorrow - (DateTime.UtcNow + Brasilia);
            if (untilTomorrow < TimeSpan.FromSeconds(5))
                untilTomorrow = TimeSpan.FromSeconds(5);
            try
            {
                await Task.Delay(untilTomorrow, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private int HourLocal()
    {
        var raw = cfg["PortalDigest:HourLocal"];
        return int.TryParse(raw, out var h) && h is >= 0 and <= 23 ? h : 20;
    }

    private async Task<bool> TrySendAsync(string dateKey, CancellationToken ct)
    {
        try
        {
            await events.EnsureTablesAsync(ct);

            await using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
            await cn.OpenAsync(ct);

            int claimed;
            try
            {
                claimed = await cn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO dbo.PortalDigestSent (DateKey, SentAt)
                    SELECT @dateKey, SYSUTCDATETIME()
                     WHERE NOT EXISTS (SELECT 1 FROM dbo.PortalDigestSent WHERE DateKey = @dateKey);
                    """,
                    new { dateKey },
                    cancellationToken: ct));
            }
            catch (SqlException ex) when (ex.Number is 2627 or 2601)
            {
                logger.LogInformation("PortalDailyDigest: {DateKey} ja enviado (concorrencia).", dateKey);
                return true;
            }

            if (claimed == 0)
            {
                logger.LogInformation("PortalDailyDigest: {DateKey} ja enviado.", dateKey);
                return true;
            }

            var success = false;
            try
            {
                var day = DateTime.ParseExact(dateKey, "yyyyMMdd", null);
                var fromUtc = day - Brasilia;
                var toUtc = day.AddHours(HourLocal()) - Brasilia;

                var rows = (await cn.QueryAsync<DigestRow>(new CommandDefinition("""
                    SELECT EventType, UserName, COUNT(*) AS Qtd
                      FROM dbo.PortalUserEvent WITH (NOLOCK)
                     WHERE CreatedAt >= @fromUtc AND CreatedAt < @toUtc
                     GROUP BY EventType, UserName
                     ORDER BY EventType, Qtd DESC
                    """,
                    new { fromUtc, toUtc },
                    cancellationToken: ct))).ToList();

                var details = (await cn.QueryAsync<DigestDetail>(new CommandDefinition("""
                    SELECT TOP (80) EventType, UserName, Detail, CreatedAt
                      FROM dbo.PortalUserEvent WITH (NOLOCK)
                     WHERE CreatedAt >= @fromUtc AND CreatedAt < @toUtc
                       AND EventType IN (
                            'hapvida_pdf','hapvida_status','hapvida_finalizar',
                            'telegrama_avulso','telegrama_import','telegrama_release',
                            'comunicado_import','comunicado_release',
                            'certificado_download','certificado_email')
                     ORDER BY CreatedAt
                    """,
                    new { fromUtc, toUtc },
                    cancellationToken: ct))).ToList();

                var body = BuildBody(dateKey, rows, details);
                success = await SendEmailAsync(dateKey, body, ct);
                if (success)
                    logger.LogInformation("PortalDailyDigest: enviado {DateKey}.", dateKey);
                else
                    logger.LogWarning("PortalDailyDigest: SendGrid falhou; {DateKey} sera tentado de novo.", dateKey);
                return success;
            }
            finally
            {
                if (!success)
                {
                    try
                    {
                        await cn.ExecuteAsync(new CommandDefinition(
                            "DELETE FROM dbo.PortalDigestSent WHERE DateKey = @dateKey",
                            new { dateKey },
                            cancellationToken: CancellationToken.None));
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "PortalDailyDigest: nao conseguiu liberar {DateKey} para retry.", dateKey);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "PortalDailyDigest: falha no ciclo {DateKey}", dateKey);
            return false;
        }
    }

    private static string BuildBody(string dateKey, List<DigestRow> rows, List<DigestDetail> details)
    {
        var day = DateTime.ParseExact(dateKey, "yyyyMMdd", null);
        var sb = new StringBuilder();
        sb.AppendLine($"Resumo do portal {day:dd/MM/yyyy} (ate 20h Brasilia)");
        sb.AppendLine("Sem texto de busca e sem e-mail de destinatario.");
        sb.AppendLine();

        AppendSection(sb, "LOGIN", rows, PortalUserEventLogger.LoginOk, PortalUserEventLogger.LoginFail);
        AppendSection(sb, "BUSCAS NO RELATORIO", rows, PortalUserEventLogger.RelatorioBusca);
        AppendSection(sb, "CERTIFICADO DE NOTIFICACAO", rows,
            PortalUserEventLogger.CertificadoDownload, PortalUserEventLogger.CertificadoEmail);
        AppendSection(sb, "HAPVIDA BOLETOS", rows,
            PortalUserEventLogger.HapvidaPdf, PortalUserEventLogger.HapvidaStatus, PortalUserEventLogger.HapvidaFinalizar);
        AppendSection(sb, "TELEGRAMA / COMUNICADOS", rows,
            PortalUserEventLogger.TelegramaAvulso, PortalUserEventLogger.TelegramaImport, PortalUserEventLogger.TelegramaRelease,
            PortalUserEventLogger.ComunicadoImport, PortalUserEventLogger.ComunicadoRelease);

        if (details.Count > 0)
        {
            sb.AppendLine("DETALHES (ids operacionais)");
            foreach (var d in details)
            {
                var when = (d.CreatedAt + Brasilia).ToString("HH:mm");
                sb.AppendLine($"- {when} {d.EventType}  {d.UserName}  {d.Detail}");
            }
            sb.AppendLine();
        }

        if (rows.Count == 0)
            sb.AppendLine("Nenhum evento H-L neste periodo.");

        return sb.ToString();
    }

    private static void AppendSection(StringBuilder sb, string title, List<DigestRow> rows, params string[] types)
    {
        sb.AppendLine(title);
        var any = false;
        foreach (var type in types)
        {
            var slice = rows.Where(r => r.EventType == type).Take(30).ToList();
            var total = rows.Where(r => r.EventType == type).Sum(r => r.Qtd);
            if (total == 0)
                continue;
            any = true;
            sb.AppendLine($"  {Label(type)}: {total}");
            foreach (var r in slice)
                sb.AppendLine($"    - {r.UserName}: {r.Qtd}");
        }

        if (!any)
            sb.AppendLine("  (nenhum)");
        sb.AppendLine();
    }

    private static string Label(string eventType) => eventType switch
    {
        PortalUserEventLogger.LoginOk => "entrou",
        PortalUserEventLogger.LoginFail => "login falhou",
        PortalUserEventLogger.RelatorioBusca => "buscas",
        PortalUserEventLogger.CertificadoDownload => "baixou",
        PortalUserEventLogger.CertificadoEmail => "enviou por e-mail",
        PortalUserEventLogger.HapvidaPdf => "PDF anexado",
        PortalUserEventLogger.HapvidaStatus => "consultou status",
        PortalUserEventLogger.HapvidaFinalizar => "finalizou remessa",
        PortalUserEventLogger.TelegramaAvulso => "telegrama avulso",
        PortalUserEventLogger.TelegramaImport => "telegrama importou",
        PortalUserEventLogger.TelegramaRelease => "telegrama liberou",
        PortalUserEventLogger.ComunicadoImport => "comunicado importou",
        PortalUserEventLogger.ComunicadoRelease => "comunicado liberou",
        _ => eventType
    };

    private async Task<bool> SendEmailAsync(string dateKey, string body, CancellationToken ct)
    {
        var to = cfg["PortalDigest:AlertEmail"]
            ?? cfg["BoletoDownload:AlertEmail"]
            ?? "rogeriorochaneves@gmail.com";
        var apiKey = cfg["SendGrid:ApiKey"] ?? Environment.GetEnvironmentVariable("SENDGRID_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            logger.LogWarning("PortalDailyDigest: SendGrid sem chave. {Body}", body);
            return false;
        }

        var client = new SendGridClient(apiKey);
        var fromEmail = cfg["SendGrid:FromEmail"] ?? "operacional@globalprinter.com.br";
        var fromName = cfg["SendGrid:FromName"] ?? "Portal Envios";
        var day = DateTime.ParseExact(dateKey, "yyyyMMdd", null);
        var msg = MailHelper.CreateSingleEmail(
            new EmailAddress(fromEmail, fromName),
            new EmailAddress(to),
            $"[Portal Envios] Resumo do dia {day:dd/MM/yyyy}",
            body,
            "<pre style=\"font-family:Segoe UI,Arial,sans-serif;white-space:pre-wrap\">"
                + WebUtility.HtmlEncode(body) + "</pre>");
        var resp = await client.SendEmailAsync(msg, ct);
        if (!resp.IsSuccessStatusCode)
        {
            logger.LogWarning("PortalDailyDigest: SendGrid {Status}", (int)resp.StatusCode);
            return false;
        }

        return true;
    }

    private sealed class DigestRow
    {
        public string EventType { get; set; } = "";
        public string UserName { get; set; } = "";
        public int Qtd { get; set; }
    }

    private sealed class DigestDetail
    {
        public string EventType { get; set; } = "";
        public string UserName { get; set; } = "";
        public string? Detail { get; set; }
        public DateTime CreatedAt { get; set; }
    }
}
