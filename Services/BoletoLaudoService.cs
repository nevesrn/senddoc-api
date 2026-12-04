using System.Globalization;
using Dapper;
using Microsoft.Data.SqlClient;
using PdfSharpCore.Drawing;
using PdfSharpCore.Drawing.Layout;
using PdfSharpCore.Pdf;

namespace SendDoc.Api.Services;

public sealed class BoletoLaudoService(IConfiguration cfg, IWebHostEnvironment env)
{
    private static readonly int[] SuccessStatuses = [12, 13, 14];
    private static readonly int[] FailureStatuses = [21, 22, 23, 27, 28];
    private static readonly TimeSpan Brasilia = TimeSpan.FromHours(-3);

    public async Task<(bool Available, string? Reason, BoletoLaudoDetail? Detail)> GetDetailAsync(
        string xid,
        DateTime? vencimento,
        CancellationToken ct)
    {
        var detail = await LoadDetailAsync(xid, vencimento, ct);
        if (detail is null)
            return (false, "envio_nao_encontrado", null);

        if (!IsLaudoStatus(detail.StatusEnvio) && detail.Events.Count == 0)
            return (false, "status_invalido", detail);

        return (true, null, detail);
    }

    public async Task<(byte[]? Pdf, string? FileName, string? Error)> GeneratePdfAsync(
        string xid,
        DateTime? vencimento,
        CancellationToken ct)
    {
        var (available, reason, detail) = await GetDetailAsync(xid, vencimento, ct);
        if (!available || detail is null)
            return (null, null, ReasonMessage(reason));

        var pdf = BuildPdf(detail);
        var kind = IsFailure(detail.StatusEnvio) ? "insucesso" : "envio";
        var fileName = $"laudo_boleto_{Sanitize(detail.XIdMessage)}_{kind}_{DateTime.UtcNow:yyyyMMddHHmmss}.pdf";
        return (pdf, fileName, null);
    }

    private async Task<BoletoLaudoDetail?> LoadDetailAsync(string xid, DateTime? vencimento, CancellationToken ct)
    {
        var xidTrim = (xid ?? "").Trim();
        if (xidTrim.Length < 2)
            return null;

        await using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
        var envio = await cn.QueryFirstOrDefaultAsync<BoletoLaudoEnvioRow>(new CommandDefinition("""
            SELECT TOP 1
                e.X_Id_Message AS XIdMessage,
                e.dtEnvio AS DtEnvio,
                e.dtVencimento AS DtVencimento,
                e.StatusEnvio AS StatusEnvio,
                e.dthrstatus AS DthrStatus,
                es.nome AS StatusNome,
                ec.codigo AS Codigo,
                ec.nome AS Nome,
                ec.email AS Email,
                ea.Arquivo_Nome AS ArquivoNome,
                c.Cliente_NickName AS Empresa
            FROM dbo.Emails e WITH (NOLOCK)
            JOIN dbo.Email_Cliente ec WITH (NOLOCK) ON e.Email_Cliente_Id = ec.Id
            JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON e.Arquivo_id = ea.Arquivo_Id
            JOIN dbo.Cliente c WITH (NOLOCK) ON ec.cliente_id = c.Cliente_Id
            LEFT JOIN dbo.Email_Status es WITH (NOLOCK) ON es.status = e.StatusEnvio
            WHERE e.X_Id_Message = @xid
              AND (@venc IS NULL OR CONVERT(date, e.dtVencimento) = @venc)
            ORDER BY e.dtEnvio DESC
            """,
            new { xid = xidTrim, venc = vencimento?.Date },
            cancellationToken: ct,
            commandTimeout: 60));

        if (envio is null)
            return null;

        IReadOnlyList<BoletoLaudoEventRow> events;
        try
        {
            var rows = await cn.QueryAsync<BoletoLaudoEventRow>(new CommandDefinition("""
                SELECT EventType, TimestampUnix, EventAt, Email, Ip, UserAgent, SgMessageId, Reason, BounceType, SmtpStatus
                FROM dbo.Email_Boleto_Evento WITH (NOLOCK)
                WHERE X_Id_Message = @xid
                ORDER BY TimestampUnix ASC, EventType ASC
                """,
                new { xid = envio.XIdMessage },
                cancellationToken: ct,
                commandTimeout: 30));
            events = rows.ToList();
        }
        catch (SqlException ex) when (ex.Number is 208 or 4060)
        {
            events = [];
        }

        return new BoletoLaudoDetail(
            envio.XIdMessage,
            envio.Email,
            envio.Nome,
            envio.Codigo,
            envio.Empresa,
            envio.ArquivoNome,
            envio.DtEnvio,
            envio.DtVencimento,
            envio.StatusEnvio,
            StatusLabel(envio.StatusEnvio, envio.StatusNome),
            FromUnix(envio.DthrStatus),
            events);
    }

    private byte[] BuildPdf(BoletoLaudoDetail detail)
    {
        var failure = IsFailure(detail.StatusEnvio);
        var title = failure
            ? "Laudo de envio — insucesso"
            : "Laudo de envio e evidencias";

        using var doc = new PdfDocument();
        doc.Info.Title = $"{title} {detail.XIdMessage}";
        doc.Info.Author = "SendDoc";
        doc.Info.Subject = "Laudo operacional de boleto (sem carimbo Serpro)";

        WindowsTtfFontResolver.Ensure();

        var page = doc.AddPage();
        page.Size = PdfSharpCore.PageSize.A4;
        var gfx = XGraphics.FromPdfPage(page);
        var tf = new XTextFormatter(gfx) { Alignment = XParagraphAlignment.Left };
        var fontTitle = CreateFont(16, XFontStyle.Bold);
        var fontLabel = CreateFont(9, XFontStyle.Bold);
        var fontValue = CreateFont(9, XFontStyle.Regular);
        var fontSmall = CreateFont(8, XFontStyle.Regular);

        XImage? logo = null;
        double y;
        try
        {
            y = DrawLogo(gfx, page, 28, out logo);
            gfx.DrawString(title, fontTitle, XBrushes.Black, new XRect(40, y, page.Width - 80, 24), XStringFormats.TopLeft);
        y += 28;
        gfx.DrawString("Global Printer — boleto Hapvida. Evidencia operacional. Nao utiliza carimbo Serpro.", fontSmall, XBrushes.DimGray,
            new XRect(40, y, page.Width - 80, 16), XStringFormats.TopLeft);
        y += 22;

        y = DrawField(gfx, tf, fontLabel, fontValue, page, y, "Obrigacao", detail.XIdMessage);
        y = DrawField(gfx, tf, fontLabel, fontValue, page, y, "Destinatario", detail.Nome);
        y = DrawField(gfx, tf, fontLabel, fontValue, page, y, "E-mail", detail.Email);
        y = DrawField(gfx, tf, fontLabel, fontValue, page, y, "Codigo / matricula", detail.Codigo);
        y = DrawField(gfx, tf, fontLabel, fontValue, page, y, "Empresa", detail.Empresa);
        y = DrawField(gfx, tf, fontLabel, fontValue, page, y, "Arquivo", detail.ArquivoNome);
        y = DrawField(gfx, tf, fontLabel, fontValue, page, y, "Vencimento", FormatDate(detail.DtVencimento));
        y = DrawField(gfx, tf, fontLabel, fontValue, page, y, "Status atual", detail.StatusLabel);
        y = DrawField(gfx, tf, fontLabel, fontValue, page, y, "Enviado", FormatDateTime(detail.DtEnvio));
        y = DrawField(gfx, tf, fontLabel, fontValue, page, y, "Ultimo status", FormatDateTime(detail.LastStatusAt));

        y += 10;
        gfx.DrawString("Eventos SendGrid registrados", fontLabel, XBrushes.Black, new XRect(40, y, page.Width - 80, 16), XStringFormats.TopLeft);
        y += 18;

        if (detail.Events.Count == 0)
        {
            y = DrawParagraph(tf, fontSmall, page, y,
                "Trilha SendGrid ainda nao gravada nesta tabela. Este laudo usa o status do SQL (Emails). Eventos detalhados (IP, motivo de bounce, sg_message_id) passam a entrar a partir da atualizacao do SendGridWebhookProcessor.");
        }
        else
        {
            foreach (var ev in detail.Events)
            {
                if (y > page.Height - 90)
                {
                    page = doc.AddPage();
                    page.Size = PdfSharpCore.PageSize.A4;
                    gfx = XGraphics.FromPdfPage(page);
                    tf = new XTextFormatter(gfx) { Alignment = XParagraphAlignment.Left };
                    y = 40;
                }

                var line = $"{ev.EventType.ToUpperInvariant()} | {FormatDateTime(ev.EventAt)} | {Dash(ev.Email)} | IP {Dash(ev.Ip)} | {Dash(ev.SgMessageId)}";
                if (!string.IsNullOrWhiteSpace(ev.Reason) || !string.IsNullOrWhiteSpace(ev.BounceType) || !string.IsNullOrWhiteSpace(ev.SmtpStatus))
                    line += $" | {Dash(ev.BounceType)} {Dash(ev.SmtpStatus)} {Dash(ev.Reason)}";

                y = DrawParagraph(tf, fontSmall, page, y, line);
            }
        }

        y = Math.Max(y + 16, page.Height - 70);
        gfx.DrawString($"Gerado em {FormatDateTime(DateTime.UtcNow)} (UTC-3). Documento operacional SendDoc.", fontSmall, XBrushes.DimGray,
            new XRect(40, y, page.Width - 80, 16), XStringFormats.TopLeft);

        using var ms = new MemoryStream();
        doc.Save(ms, false);
        return ms.ToArray();
        }
        finally
        {
            logo?.Dispose();
        }
    }

    private static XFont CreateFont(double size, XFontStyle style)
        => new("Arial", size, style);

    private double DrawLogo(XGraphics gfx, PdfPage page, double y, out XImage? logo)
    {
        logo = TryLoadLogo();
        if (logo is null)
            return y;

        const double logoH = 52;
        var logoW = logo.PixelWidth * (logoH / Math.Max(1, logo.PixelHeight));
        logoW = Math.Min(logoW, page.Width - 80);
        gfx.DrawImage(logo, 40, y, logoW, logoH);
        return y + logoH + 18;
    }

    private XImage? TryLoadLogo()
    {
        try
        {
            var path = MaterializeLogoFile();
            if (path is null)
                return null;
            return XImage.FromFile(path);
        }
        catch
        {
            return null;
        }
    }

    private string? MaterializeLogoFile()
    {
        foreach (var path in LogoPaths())
        {
            if (File.Exists(path))
                return path;
        }

        var embedded = typeof(BoletoLaudoService).Assembly.GetManifestResourceStream("logo_globalprinter.png");
        if (embedded is null)
            return null;

        var temp = Path.Combine(Path.GetTempPath(), "senddoc_logo_globalprinter.png");
        File.WriteAllBytes(temp, ReadAll(embedded));
        return temp;
    }

    private IEnumerable<string> LogoPaths()
    {
        var webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
        yield return Path.Combine(env.ContentRootPath, "Resources", "Laudo", "logo_globalprinter.png");
        yield return Path.Combine(AppContext.BaseDirectory, "Resources", "Laudo", "logo_globalprinter.png");
        yield return Path.Combine(webRoot, "resources", "laudo", "logo_globalprinter.png");
        yield return Path.Combine(env.ContentRootPath, "wwwroot", "resources", "laudo", "logo_globalprinter.png");
        yield return Path.Combine(AppContext.BaseDirectory, "wwwroot", "resources", "laudo", "logo_globalprinter.png");
    }

    private static byte[] ReadAll(Stream stream)
    {
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static double DrawField(
        XGraphics gfx,
        XTextFormatter tf,
        XFont fontLabel,
        XFont fontValue,
        PdfPage page,
        double y,
        string label,
        string? value)
    {
        gfx.DrawString(label, fontLabel, XBrushes.DimGray, new XRect(40, y, 150, 14), XStringFormats.TopLeft);
        tf.DrawString(Dash(value), fontValue, XBrushes.Black, new XRect(190, y, page.Width - 230, 28));
        return y + 18;
    }

    private static double DrawParagraph(XTextFormatter tf, XFont font, PdfPage page, double y, string text)
    {
        tf.DrawString(text, font, XBrushes.Black, new XRect(40, y, page.Width - 80, 42));
        return y + 36;
    }

    private static bool IsLaudoStatus(int status)
        => SuccessStatuses.Contains(status) || FailureStatuses.Contains(status);

    private static bool IsFailure(int status)
        => status is >= 21 and <= 29;

    private static string StatusLabel(int status, string? nome)
    {
        if (!string.IsNullOrWhiteSpace(nome))
            return nome.Trim();
        return status switch
        {
            11 => "Processado",
            12 => "Entregue",
            13 => "Clique",
            14 => "Aberto",
            21 => "Bounce",
            22 => "Adiado",
            23 => "Descartado",
            27 => "Spam report",
            28 => "Descadastro",
            _ => status.ToString(CultureInfo.InvariantCulture)
        };
    }

    private static DateTime? FromUnix(long? unix)
    {
        if (unix is null or <= 0)
            return null;
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(unix.Value).UtcDateTime;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatDate(DateTime? value)
        => value.HasValue ? value.Value.ToString("dd/MM/yyyy", CultureInfo.GetCultureInfo("pt-BR")) : "—";

    private static string FormatDateTime(DateTime? value)
    {
        if (!value.HasValue)
            return "—";
        var dt = value.Value;
        if (dt.Kind == DateTimeKind.Utc)
            dt = DateTime.SpecifyKind(dt.Add(Brasilia), DateTimeKind.Unspecified);
        return dt.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.GetCultureInfo("pt-BR")) + " GMT-03:00";
    }

    private static string Dash(string? value)
        => string.IsNullOrWhiteSpace(value) ? "—" : value.Trim();

    private static string Sanitize(string value)
    {
        var chars = value.Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_').ToArray();
        return chars.Length == 0 ? "boleto" : new string(chars);
    }

    private static string ReasonMessage(string? reason) => reason switch
    {
        "envio_nao_encontrado" => "Obrigacao nao encontrada.",
        "status_invalido" => "Laudo disponivel apos envio processado com entrega, abertura, clique ou insucesso (bounce/dropped).",
        _ => "Laudo indisponivel."
    };
}

public sealed record BoletoLaudoDetail(
    string XIdMessage,
    string? Email,
    string? Nome,
    string? Codigo,
    string? Empresa,
    string? ArquivoNome,
    DateTime? DtEnvio,
    DateTime? DtVencimento,
    int StatusEnvio,
    string StatusLabel,
    DateTime? LastStatusAt,
    IReadOnlyList<BoletoLaudoEventRow> Events);

internal sealed class BoletoLaudoEnvioRow
{
    public string XIdMessage { get; set; } = "";
    public DateTime? DtEnvio { get; set; }
    public DateTime? DtVencimento { get; set; }
    public int StatusEnvio { get; set; }
    public long? DthrStatus { get; set; }
    public string? StatusNome { get; set; }
    public string? Codigo { get; set; }
    public string? Nome { get; set; }
    public string? Email { get; set; }
    public string? ArquivoNome { get; set; }
    public string? Empresa { get; set; }
}

public sealed class BoletoLaudoEventRow
{
    public string EventType { get; set; } = "";
    public long TimestampUnix { get; set; }
    public DateTime EventAt { get; set; }
    public string? Email { get; set; }
    public string? Ip { get; set; }
    public string? UserAgent { get; set; }
    public string? SgMessageId { get; set; }
    public string? Reason { get; set; }
    public string? BounceType { get; set; }
    public string? SmtpStatus { get; set; }
}
