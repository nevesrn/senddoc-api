using System.Text;
using System.Text.RegularExpressions;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

internal static class ComunicadosEspeciaisTemplateHtml
{
    public const int DefaultEmailWidthPx = 600;

    private static readonly Regex PlaceholderRegex = new("{{(.*?)}}", RegexOptions.CultureInvariant);

    /// <summary>CSS inline para limitar largura e quebrar texto longo (URLs, CNPJ, etc.).</summary>
    public static string EmailRootInlineStyle(int widthPx = DefaultEmailWidthPx) =>
        $"max-width:{widthPx}px;width:100%;margin:0 auto;overflow-wrap:anywhere;word-wrap:break-word;word-break:break-word;";

    public static string EmailLayoutStyleBlock(int widthPx = DefaultEmailWidthPx) =>
        "img { max-width: 100% !important; height: auto !important; }" +
        "table { max-width: 100%; table-layout: fixed; }" +
        "body, p, div, span, td, th, li, a, h1, h2, h3, h4 { overflow-wrap: anywhere; word-wrap: break-word; word-break: break-word; }" +
        "pre { white-space: pre-wrap; overflow-wrap: anywhere; word-wrap: break-word; }" +
        ".sd-email-root { " + EmailRootInlineStyle(widthPx) + " }";

    public static string Render(string html, IReadOnlyDictionary<string, string> values)
    {
        html = NormalizeBrokenTemplateVariables(html);
        html = PlaceholderRegex.Replace(html, m =>
        {
            var key = m.Groups[1].Value.Trim();
            return values.TryGetValue(key, out var value) ? value : m.Value;
        });
        return ComunicadosEspeciaisHtmlImageInliner.EnsureHttpsImageUrls(html);
    }

    /// <summary>
    /// Aplica limite de largura e quebra de linha. Fragmentos TinyMCE recebem wrapper;
    /// HTML completo (legado SendGrid) recebe apenas CSS extra no head.
    /// </summary>
    public static string ApplyLayoutConstraints(string html, int widthPx = DefaultEmailWidthPx)
    {
        if (string.IsNullOrWhiteSpace(html))
            return html;

        if (IsFullHtmlDocument(html))
            return InjectLayoutStylesIntoDocument(html, widthPx);

        return $"<div class=\"sd-email-root\" style=\"{EmailRootInlineStyle(widthPx)}\">{html}</div>";
    }

    public static string WrapForPreviewDocument(string html, int widthPx = DefaultEmailWidthPx)
    {
        if (string.IsNullOrWhiteSpace(html))
            return html;

        if (IsFullHtmlDocument(html))
            return InjectLayoutStylesIntoDocument(html, widthPx);

        var body = ApplyLayoutConstraints(html, widthPx);
        return "<!DOCTYPE html><html lang=\"pt-BR\"><head><meta charset=\"utf-8\">" +
               "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">" +
               "<style>" + EmailLayoutStyleBlock(widthPx) + "</style></head>" +
               "<body style=\"margin:0;padding:12px;background:#fff;\">" + body + "</body></html>";
    }

    private static bool IsFullHtmlDocument(string html)
    {
        var trimmed = html.AsSpan().TrimStart();
        return trimmed.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase)
               || html.Contains("<html", StringComparison.OrdinalIgnoreCase);
    }

    private static string InjectLayoutStylesIntoDocument(string html, int widthPx)
    {
        var block = "<style type=\"text/css\">" + EmailLayoutStyleBlock(widthPx) + "</style>";
        var idx = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
            return html.Insert(idx, block);

        return block + html;
    }

    public static IReadOnlyList<string> ExtractPlaceholders(string html)
    {
        html = NormalizeBrokenTemplateVariables(html ?? "");
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in PlaceholderRegex.Matches(html))
        {
            var key = m.Groups[1].Value.Trim();
            if (!string.IsNullOrWhiteSpace(key))
                set.Add(key);
        }

        return set.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string NormalizeBrokenTemplateVariables(string html)
    {
        html = html
            .Replace("{{ carimbo }}", "{{carimbo}}", StringComparison.OrdinalIgnoreCase)
            .Replace("{{CARIMBO}}", "{{carimbo}}", StringComparison.OrdinalIgnoreCase);

        return Regex.Replace(
            html,
            @"\{\s*</span>\s*</a>\s*<span\b[^>]*>\s*\{([A-Za-z0-9_]+)\}\}",
            "{{$1}}",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    internal const string InadimplenciaTableContainerStyle =
        "width:90%;margin:10px auto;padding:10px;background-color:#ff5a1f;" +
        "border:2px solid #ffffff;border-radius:12px;overflow:hidden;border-collapse:separate;";

    internal const string InadimplenciaTableInnerStyle =
        "width:100%;border-collapse:collapse;color:#ffffff;font-family:Arial,Helvetica,sans-serif;";

    /// <summary>
    /// Garante o bloco laranja com cantos arredondados no preview/PDF, mesmo quando o HTML veio do banco sem style inline.
    /// </summary>
    public static string EnsureInadimplenciaTableStyles(string html)
    {
        if (string.IsNullOrWhiteSpace(html) || !html.Contains("table-container", StringComparison.OrdinalIgnoreCase))
            return html;

        html = Regex.Replace(
            html,
            @"<table\s+class=""table-container""(?!\s+style)([^>]*)>",
            $"<table class=\"table-container\" style=\"{InadimplenciaTableContainerStyle}\"$1>",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        html = Regex.Replace(
            html,
            @"(<table\s+class=""table-container""[^>]*>\s*<tr>\s*<td[^>]*>\s*)<table(?!\s+style)([^>]*)>",
            $"$1<table style=\"{InadimplenciaTableInnerStyle}\"$2>",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        return html;
    }

    public static string ReadLegacyFile(string resourcePath, string fileName)
    {
        var path = Path.Combine(resourcePath, fileName);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Template legado nao encontrado: {fileName}", path);

        return File.ReadAllText(path, Encoding.UTF8);
    }
}
