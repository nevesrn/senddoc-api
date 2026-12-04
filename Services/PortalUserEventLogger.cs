using System.Security.Claims;
using Dapper;
using Microsoft.Data.SqlClient;

namespace SendDoc.Api.Services;

/// <summary>
/// Auditoria de acoes do portal para o resumo diario (login, busca, certificado, Hapvida, telegrama/comunicados).
/// Falha de gravacao nao interrompe o pedido.
/// </summary>
public sealed class PortalUserEventLogger(IConfiguration cfg, ILogger<PortalUserEventLogger> logger)
{
    public const string LoginOk = "login_ok";
    public const string LoginFail = "login_fail";
    public const string RelatorioBusca = "relatorio_busca";
    public const string CertificadoDownload = "certificado_download";
    public const string CertificadoEmail = "certificado_email";
    public const string HapvidaPdf = "hapvida_pdf";
    public const string HapvidaStatus = "hapvida_status";
    public const string HapvidaFinalizar = "hapvida_finalizar";
    public const string TelegramaAvulso = "telegrama_avulso";
    public const string TelegramaImport = "telegrama_import";
    public const string TelegramaRelease = "telegrama_release";
    public const string ComunicadoImport = "comunicado_import";
    public const string ComunicadoRelease = "comunicado_release";

    private static int _tableReady;

    public async Task LogAsync(
        HttpContext? ctx,
        string eventType,
        string? detail = null,
        string? userName = null,
        CancellationToken ct = default)
    {
        try
        {
            await EnsureTablesAsync(ct);

            var user = Trunc(userName, 200);
            if (string.IsNullOrWhiteSpace(user))
                user = Trunc(UserFrom(ctx), 200);
            if (string.IsNullOrWhiteSpace(user))
                user = "(anonimo)";

            await using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
            await cn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO dbo.PortalUserEvent (UserName, EventType, Detail, Ip, CreatedAt)
                VALUES (@user, @eventType, @detail, @ip, SYSUTCDATETIME());
                """,
                new
                {
                    user,
                    eventType = Trunc(eventType, 40),
                    detail = Trunc(detail, 200),
                    ip = ClientIp(ctx)
                },
                cancellationToken: ct));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "PortalUserEvent: falha ao gravar {EventType}", eventType);
        }
    }

    public static string ClassifySearchDetail(string? q)
    {
        var raw = (q ?? "").Trim();
        if (raw.Length == 0)
            return "tipo=vazio;len=0";
        if (long.TryParse(raw, out _))
            return "tipo=numero;len=" + raw.Length;
        if (raw.Length > 1
            && (raw[0] is 'N' or 'n' or 'C' or 'c')
            && long.TryParse(raw.AsSpan(1), out _))
            return "tipo=xid;len=" + raw.Length;
        if (raw.Contains('@'))
            return "tipo=email;len=" + raw.Length;
        return "tipo=codigo;len=" + raw.Length;
    }

    public async Task EnsureTablesAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _tableReady) == 1)
            return;

        await using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
        await cn.OpenAsync(ct);
        await cn.ExecuteAsync(new CommandDefinition("""
            IF OBJECT_ID(N'dbo.PortalUserEvent', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.PortalUserEvent (
                    Id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    UserName nvarchar(200) NOT NULL,
                    EventType nvarchar(40) NOT NULL,
                    Detail nvarchar(200) NULL,
                    Ip nvarchar(64) NULL,
                    CreatedAt datetime2 NOT NULL CONSTRAINT DF_PortalUserEvent_CreatedAt DEFAULT SYSUTCDATETIME()
                );
                CREATE INDEX IX_PortalUserEvent_CreatedAt_Type
                    ON dbo.PortalUserEvent (CreatedAt, EventType);
            END

            IF OBJECT_ID(N'dbo.PortalDigestSent', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.PortalDigestSent (
                    DateKey char(8) NOT NULL PRIMARY KEY,
                    SentAt datetime2 NOT NULL CONSTRAINT DF_PortalDigestSent_SentAt DEFAULT SYSUTCDATETIME()
                );
            END
            """, cancellationToken: ct));
        Volatile.Write(ref _tableReady, 1);
    }

    private static string UserFrom(HttpContext? ctx)
    {
        var name = ctx?.User?.Identity?.Name?.Trim();
        if (!string.IsNullOrWhiteSpace(name))
            return name;
        return ctx?.User?.FindFirst(ClaimTypes.Name)?.Value?.Trim() ?? "";
    }

    private static string? ClientIp(HttpContext? ctx)
    {
        if (ctx is null)
            return null;
        var fwd = ctx.Request.Headers["X-Forwarded-For"].ToString();
        if (!string.IsNullOrWhiteSpace(fwd))
            return Trunc(fwd.Split(',')[0].Trim(), 64);
        return Trunc(ctx.Connection.RemoteIpAddress?.ToString(), 64);
    }

    private static string Trunc(string? value, int max)
    {
        value ??= "";
        value = value.Trim();
        return value.Length <= max ? value : value[..max];
    }
}
