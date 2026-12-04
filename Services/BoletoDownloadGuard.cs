using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using Dapper;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SendGrid;
using SendGrid.Helpers.Mail;

namespace SendDoc.Api.Services;

/// <summary>
/// Teto de download/reenvio de boleto por usuario e aviso de loop / acesso via API.
/// </summary>
public sealed class BoletoDownloadGuard(IConfiguration cfg, ILogger<BoletoDownloadGuard> logger)
{
    public const int DefaultDailyLimit = 50;
    private static readonly TimeSpan Brasilia = TimeSpan.FromHours(-3);
    private static readonly ConcurrentDictionary<string, byte> AlertsSent = new(StringComparer.OrdinalIgnoreCase);
    private static int _tableReady;

    public async Task<IResult?> AuthorizeAsync(HttpContext ctx, string xid, string action, CancellationToken ct)
    {
        var userName = ctx.User?.Identity?.Name?.Trim();
        if (string.IsNullOrWhiteSpace(userName))
            userName = ctx.User?.FindFirst(ClaimTypes.Name)?.Value?.Trim();
        if (string.IsNullOrWhiteSpace(userName))
            return Results.Unauthorized();

        var source = ClassifySource(ctx);
        var ip = ClientIp(ctx);
        var ua = Trunc(ctx.Request.Headers.UserAgent.ToString(), 400);
        var referer = Trunc(ctx.Request.Headers.Referer.ToString(), 400);

        try
        {
            await EnsureTableAsync(ct);
            await using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
            await cn.OpenAsync(ct);

            if (!await EmpresaPodeAcessarXidAsync(cn, ctx.User, xid, ct))
                return Results.NotFound(new { message = "Obrigacao nao encontrada." });

            var (dayStartUtc, dayEndUtc) = TodayBrasiliaUtcRange();
            var usedToday = await cn.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT COUNT(*)
                  FROM dbo.BoletoDownloadAudit WITH (NOLOCK)
                 WHERE UserName = @user
                   AND CreatedAt >= @fromUtc
                   AND CreatedAt < @toUtc
                """,
                new { user = userName, fromUtc = dayStartUtc, toUtc = dayEndUtc },
                cancellationToken: ct));

            var limit = DailyLimit();
            if (usedToday >= limit)
            {
                await TryAlertAsync(
                    "limite",
                    userName,
                    $"Usuario {userName} atingiu o limite de {limit} boletos no dia (Brasilia).\nAcao={action} Origem={source} IP={ip}\nXid={xid}",
                    ct);
                return Results.Json(new
                {
                    message = $"Limite de {limit} boletos por usuario por dia. Tente novamente amanha."
                }, statusCode: StatusCodes.Status429TooManyRequests);
            }

            var burstFrom = DateTime.UtcNow.AddMinutes(-5);
            var burst = await cn.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT COUNT(*)
                  FROM dbo.BoletoDownloadAudit WITH (NOLOCK)
                 WHERE UserName = @user
                   AND CreatedAt >= @fromUtc
                """,
                new { user = userName, fromUtc = burstFrom },
                cancellationToken: ct));

            await cn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO dbo.BoletoDownloadAudit
                    (UserName, Xid, Source, Action, Ip, UserAgent, Referer, CreatedAt)
                VALUES
                    (@user, @xid, @source, @action, @ip, @ua, @referer, SYSUTCDATETIME());
                """,
                new
                {
                    user = userName,
                    xid = Trunc(xid, 80),
                    source,
                    action = Trunc(action, 30),
                    ip,
                    ua,
                    referer
                },
                cancellationToken: ct));

            if (string.Equals(source, "api", StringComparison.OrdinalIgnoreCase))
            {
                await TryAlertAsync(
                    "api:" + userName,
                    userName,
                    $"Acesso a boleto FORA do portal (API/script).\nUsuario={userName}\nAcao={action} Xid={xid}\nIP={ip}\nUser-Agent={ua}\nReferer={referer}\nOrigem classificada=api",
                    ct);
            }

            if (burst + 1 >= 10)
            {
                await TryAlertAsync(
                    "loop:" + userName,
                    userName,
                    $"Possivel loop de download de boleto.\nUsuario={userName} fez {burst + 1} tentativas em 5 minutos.\nAcao={action} Origem={source} IP={ip}\nXid={xid}\nUser-Agent={ua}",
                    ct);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "BoletoDownloadGuard: falha ao auditar; download segue para nao interromper o portal.");
        }

        return null;
    }

    private int DailyLimit()
    {
        var raw = cfg["BoletoDownload:DailyLimit"];
        return int.TryParse(raw, out var n) && n > 0 ? n : DefaultDailyLimit;
    }

    private static (DateTime StartUtc, DateTime EndUtc) TodayBrasiliaUtcRange()
    {
        var local = DateTime.UtcNow + Brasilia;
        var startLocal = local.Date;
        var startUtc = startLocal - Brasilia;
        return (startUtc, startUtc.AddDays(1));
    }

    private static string ClassifySource(HttpContext ctx)
    {
        var ui = ctx.Request.Headers["X-SendDoc-UI"].ToString().Trim();
        if (ui.Equals("portal", StringComparison.OrdinalIgnoreCase))
            return "portal";

        var referer = ctx.Request.Headers.Referer.ToString();
        var origin = ctx.Request.Headers.Origin.ToString();
        if (LooksLikePortal(referer) || LooksLikePortal(origin))
            return "portal";

        return "api";
    }

    private static bool LooksLikePortal(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        return value.Contains("portalenvios", StringComparison.OrdinalIgnoreCase)
            || value.Contains("globalprinter", StringComparison.OrdinalIgnoreCase)
            || value.Contains("10.100.100.12", StringComparison.OrdinalIgnoreCase)
            || value.Contains("localhost:5173", StringComparison.OrdinalIgnoreCase);
    }

    private static string ClientIp(HttpContext ctx)
    {
        var fwd = ctx.Request.Headers["X-Forwarded-For"].ToString();
        if (!string.IsNullOrWhiteSpace(fwd))
            return Trunc(fwd.Split(',')[0].Trim(), 64);
        return Trunc(ctx.Connection.RemoteIpAddress?.ToString() ?? "", 64);
    }

    private static string Trunc(string? value, int max)
    {
        value ??= "";
        return value.Length <= max ? value : value[..max];
    }

    private async Task<bool> EmpresaPodeAcessarXidAsync(SqlConnection cn, ClaimsPrincipal? user, string xid, CancellationToken ct)
    {
        if (user?.IsInRole("admin") == true || user?.FindFirst("nivel")?.Value == "4")
            return true;

        var empresaRaw = user?.FindFirst("empresaId")?.Value;
        if (!int.TryParse(empresaRaw, out var empresaId))
            return true;

        var dono = await cn.QueryFirstOrDefaultAsync<int?>(new CommandDefinition("""
            SELECT TOP 1 ec.cliente_id
              FROM dbo.Emails e WITH (NOLOCK)
              JOIN dbo.Email_Cliente ec WITH (NOLOCK) ON e.Email_Cliente_Id = ec.Id
             WHERE e.X_Id_Message = @xid
            ORDER BY e.dtEnvio DESC
            """,
            new { xid },
            cancellationToken: ct));
        if (!dono.HasValue)
            return true;
        return dono.Value == empresaId;
    }

    private async Task EnsureTableAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _tableReady) == 1)
            return;

        await using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
        await cn.OpenAsync(ct);
        await cn.ExecuteAsync(new CommandDefinition("""
            IF OBJECT_ID(N'dbo.BoletoDownloadAudit', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.BoletoDownloadAudit (
                    Id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    UserName nvarchar(200) NOT NULL,
                    Xid nvarchar(80) NULL,
                    Source nvarchar(20) NOT NULL,
                    Action nvarchar(30) NOT NULL,
                    Ip nvarchar(64) NULL,
                    UserAgent nvarchar(400) NULL,
                    Referer nvarchar(400) NULL,
                    CreatedAt datetime2 NOT NULL CONSTRAINT DF_BoletoDownloadAudit_CreatedAt DEFAULT SYSUTCDATETIME()
                );
                CREATE INDEX IX_BoletoDownloadAudit_User_CreatedAt
                    ON dbo.BoletoDownloadAudit (UserName, CreatedAt);
            END
            """, cancellationToken: ct));
        Volatile.Write(ref _tableReady, 1);
    }

    private async Task TryAlertAsync(string kind, string userName, string body, CancellationToken ct)
    {
        var day = (DateTime.UtcNow + Brasilia).ToString("yyyyMMdd");
        var key = day + ":" + kind;
        if (!AlertsSent.TryAdd(key, 1))
            return;

        var to = cfg["BoletoDownload:AlertEmail"] ?? "rogeriorochaneves@gmail.com";
        var apiKey = cfg["SendGrid:ApiKey"] ?? Environment.GetEnvironmentVariable("SENDGRID_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            logger.LogWarning("BoletoDownloadGuard: alerta nao enviado (SendGrid sem chave). {Body}", body);
            return;
        }

        try
        {
            var client = new SendGridClient(apiKey);
            var fromEmail = cfg["SendGrid:FromEmail"] ?? "operacional@globalprinter.com.br";
            var fromName = cfg["SendGrid:FromName"] ?? "Portal Envios";
            var msg = MailHelper.CreateSingleEmail(
                new EmailAddress(fromEmail, fromName),
                new EmailAddress(to),
                "[Portal Envios] Alerta de download de boleto",
                body,
                "<pre style=\"font-family:Segoe UI,Arial,sans-serif;white-space:pre-wrap\">"
                    + WebUtility.HtmlEncode(body) + "</pre>");
            var resp = await client.SendEmailAsync(msg, ct);
            if (!resp.IsSuccessStatusCode)
                logger.LogWarning("BoletoDownloadGuard: SendGrid {Status} ao alertar {To}", (int)resp.StatusCode, to);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "BoletoDownloadGuard: falha ao enviar alerta");
            AlertsSent.TryRemove(key, out _);
        }
    }
}
