using System.Text.RegularExpressions;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Kernel.Pdf.Canvas.Parser.Listener;
using SendDoc.Api.Services;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

internal static class ComunicadosEspeciaisWhatsAppLetterPdf
{
    public const int MinPdfBytes = 3000;
    private const int MinExtractedTextChars = 25;

    public static async Task<(byte[]? Pdf, string Diagnostics)> TryGenerateAsync(
        string html,
        string debugName,
        string webRoot,
        string contentRoot,
        IConfiguration configuration,
        ICertificateComunicadoNovoService certSvc,
        CancellationToken ct,
        bool htmlAlreadyPreparedForPdf = false)
    {
        if (string.IsNullOrWhiteSpace(html))
            return (null, "html_empty");

        var htmlOutDir = ComunicadosEspeciaisPdfNativePaths.ResolveHtmlOutDir(configuration, webRoot, contentRoot);
        Directory.CreateDirectory(htmlOutDir);
        var safeName = SanitizeDebugName(debugName);
        var dinkPath = ComunicadosEspeciaisPdfNativePaths.ResolveDinkNativeDirectory(configuration, webRoot, contentRoot);
        var useDink = !string.IsNullOrWhiteSpace(dinkPath) && Directory.Exists(dinkPath);

        var attempts = new List<string>();

        async Task<(byte[]? Pdf, string Note)> TryOnceAsync(string candidateHtml, string label, bool skipFullPrepare)
        {
            string prepared;
            if (skipFullPrepare)
            {
                prepared = ComunicadosEspeciaisHtmlImageInliner.SanitizeCssForPdf(candidateHtml);
                prepared = EnsureHtmlEnvelope(prepared);
            }
            else
            {
                prepared = await ComunicadosEspeciaisHtmlImageInliner.PrepareHtmlForPdfAsync(
                    candidateHtml, webRoot, configuration, ct);
            }
            prepared = ForceReadablePdfCss(prepared);

            var sourcePath = Path.Combine(htmlOutDir, $"{safeName}_whatsapp_{label}.html");
            await File.WriteAllTextAsync(sourcePath, prepared, ct);

            var pdfPath = await certSvc.TryGenerateHtmlPdfAsync(prepared, $"{safeName}_whatsapp_{label}", ct);
            byte[]? pdf = null;
            if (!string.IsNullOrWhiteSpace(pdfPath) && File.Exists(pdfPath))
                pdf = await File.ReadAllBytesAsync(pdfPath, ct);

            if (!IsValidLetterPdf(pdf, out var invalidReason))
            {
                var preview = await ComunicadosEspeciaisPreviewPdfGenerator.TryGenerateAsync(
                    prepared, htmlOutDir, dinkPath, useDink, ct);
                if (IsValidLetterPdf(preview, out invalidReason))
                    pdf = preview;
            }
            var savedPdfPath = await SaveDiagnosticPdfAsync(htmlOutDir, $"{safeName}_whatsapp_{label}", pdf, ct);

            var externalImages = CountExternalImageSources(prepared);
            var dataUriImages = CountDataUriImages(prepared);
            var textChars = pdf is null ? 0 : CountExtractedTextChars(pdf);
            var note =
                $"{label}: htmlLen={prepared.Length}, externalImages={externalImages}, dataUriImages={dataUriImages}, " +
                $"pdfBytes={pdf?.Length ?? 0}, textChars={textChars}, valid={IsValidLetterPdf(pdf, out _)}, reason={invalidReason}, pdfPath={savedPdfPath}";
            return (pdf, note);
        }

        var (pdf1, note1) = await TryOnceAsync(html, "prepared", skipFullPrepare: htmlAlreadyPreparedForPdf);
        attempts.Add(note1);
        if (IsValidLetterPdf(pdf1, out _))
        {
            return (pdf1, BuildDiagnostics(safeName, htmlOutDir, dinkPath, attempts, pdf1));
        }

        if (htmlAlreadyPreparedForPdf)
        {
            var (pdf2, note2) = await TryOnceAsync(html, "reinline", skipFullPrepare: false);
            attempts.Add(note2);
            if (IsValidLetterPdf(pdf2, out _))
                return (pdf2, BuildDiagnostics(safeName, htmlOutDir, dinkPath, attempts, pdf2));

            pdf1 = pdf2 ?? pdf1;
        }

        return (pdf1, BuildDiagnostics(safeName, htmlOutDir, dinkPath, attempts, pdf1));
    }

    /// <summary>Gera PDF via Dink/HtmlRenderer (SRV-101 worker, sem CertificateComunicadoNovoService).</summary>
    public static async Task<(byte[]? Pdf, string Diagnostics)> TryGeneratePreviewOnlyAsync(
        string html,
        string debugName,
        string webRoot,
        string contentRoot,
        IConfiguration configuration,
        CancellationToken ct,
        bool htmlAlreadyPreparedForPdf = false)
    {
        if (string.IsNullOrWhiteSpace(html))
            return (null, "html_empty");

        var htmlOutDir = ComunicadosEspeciaisPdfNativePaths.ResolveHtmlOutDir(configuration, webRoot, contentRoot);
        Directory.CreateDirectory(htmlOutDir);
        var safeName = SanitizeDebugName(debugName);
        var dinkPath = ComunicadosEspeciaisPdfNativePaths.ResolveDinkNativeDirectory(configuration, webRoot, contentRoot);
        var useDink = !string.IsNullOrWhiteSpace(dinkPath) && Directory.Exists(dinkPath);
        var attempts = new List<string>();

        async Task<(byte[]? Pdf, string Note)> TryOnceAsync(string candidateHtml, string label, bool skipFullPrepare)
        {
            string prepared;
            if (skipFullPrepare)
            {
                prepared = ComunicadosEspeciaisHtmlImageInliner.SanitizeCssForPdf(candidateHtml);
                prepared = EnsureHtmlEnvelope(prepared);
            }
            else
            {
                prepared = await ComunicadosEspeciaisHtmlImageInliner.PrepareHtmlForPdfAsync(
                    candidateHtml, webRoot, configuration, ct);
            }
            prepared = ForceReadablePdfCss(prepared);

            var sourcePath = Path.Combine(htmlOutDir, $"{safeName}_worker_{label}.html");
            await File.WriteAllTextAsync(sourcePath, prepared, ct);

            var pdf = await ComunicadosEspeciaisPreviewPdfGenerator.TryGenerateAsync(
                prepared, htmlOutDir, dinkPath, useDink, ct);

            var externalImages = CountExternalImageSources(prepared);
            var dataUriImages = CountDataUriImages(prepared);
            var textChars = pdf is null ? 0 : CountExtractedTextChars(pdf);
            var valid = IsValidLetterPdf(pdf, out var invalidReason);
            var savedPdfPath = await SaveDiagnosticPdfAsync(htmlOutDir, $"{safeName}_worker_{label}", pdf, ct);
            var note =
                $"{label}: htmlLen={prepared.Length}, externalImages={externalImages}, dataUriImages={dataUriImages}, " +
                $"pdfBytes={pdf?.Length ?? 0}, textChars={textChars}, valid={valid}, reason={invalidReason}, pdfPath={savedPdfPath}";
            return (pdf, note);
        }

        var (pdf1, note1) = await TryOnceAsync(html, "prepared", skipFullPrepare: htmlAlreadyPreparedForPdf);
        attempts.Add(note1);
        if (IsValidLetterPdf(pdf1, out _))
            return (pdf1, BuildDiagnostics(safeName, htmlOutDir, dinkPath, attempts, pdf1));

        if (htmlAlreadyPreparedForPdf)
        {
            var (pdf2, note2) = await TryOnceAsync(html, "reinline", skipFullPrepare: false);
            attempts.Add(note2);
            if (IsValidLetterPdf(pdf2, out _))
                return (pdf2, BuildDiagnostics(safeName, htmlOutDir, dinkPath, attempts, pdf2));
            pdf1 = pdf2 ?? pdf1;
        }

        return (pdf1, BuildDiagnostics(safeName, htmlOutDir, dinkPath, attempts, pdf1));
    }

    public static bool IsValidLetterPdf(byte[]? pdf, out string reason)
    {
        reason = "ok";
        if (pdf is null || pdf.Length == 0)
        {
            reason = "pdf_missing";
            return false;
        }

        if (pdf.Length < MinPdfBytes)
        {
            reason = $"pdf_too_small:{pdf.Length}";
            return false;
        }

        var textChars = CountExtractedTextChars(pdf);
        if (textChars >= MinExtractedTextChars)
            return true;

        reason = $"pdf_likely_blank:textChars={textChars},pdfBytes={pdf.Length}";
        return false;
    }

    private static int CountExtractedTextChars(byte[] pdf)
    {
        try
        {
            using var ms = new MemoryStream(pdf);
            using var reader = new PdfReader(ms);
            using var doc = new PdfDocument(reader);
            if (doc.GetNumberOfPages() < 1)
                return 0;

            var text = PdfTextExtractor.GetTextFromPage(doc.GetPage(1), new LocationTextExtractionStrategy()) ?? string.Empty;
            return text.Count(char.IsLetterOrDigit);
        }
        catch
        {
            return 0;
        }
    }

    private static string BuildDiagnostics(
        string safeName,
        string htmlOutDir,
        string? dinkPath,
        IReadOnlyList<string> attempts,
        byte[]? pdf)
    {
        var textChars = pdf is null ? 0 : CountExtractedTextChars(pdf);
        var valid = IsValidLetterPdf(pdf, out var reason);
        return string.Join("; ", new[]
        {
            $"htmlOutDir={htmlOutDir}",
            $"dinkPath={dinkPath}",
            $"pdfBytes={pdf?.Length ?? 0}",
            $"textChars={textChars}",
            $"valid={valid}",
            $"reason={reason}",
            string.Join(" | ", attempts)
        });
    }

    private static string EnsureHtmlEnvelope(string html)
    {
        if (!html.Contains("charset", StringComparison.OrdinalIgnoreCase))
            html = html.Replace("<head>", "<head><meta charset=\"utf-8\">", StringComparison.OrdinalIgnoreCase);

        var lower = html.TrimStart().ToLowerInvariant();
        if (!lower.Contains("<html") || !lower.Contains("<body"))
            html = "<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head><body>" + html + "</body></html>";

        return html;
    }

    private static string ForceReadablePdfCss(string html)
    {
        const string css = """
<style id="senddoc-whatsapp-pdf-readable">
html, body { background: #fff !important; color: #111 !important; }
body, body *:not(img):not(svg):not(path) {
  color: #111 !important;
  text-shadow: none !important;
  opacity: 1 !important;
  visibility: visible !important;
}
a, p, div, span, strong, b, table, tr, td, th, li, h1, h2, h3, h4, h5, h6 {
  color: #111 !important;
}
</style>
""";

        if (html.Contains("senddoc-whatsapp-pdf-readable", StringComparison.OrdinalIgnoreCase))
            return html;

        if (html.Contains("</head>", StringComparison.OrdinalIgnoreCase))
            return Regex.Replace(html, "</head>", css + "</head>", RegexOptions.IgnoreCase);

        return css + html;
    }

    private static async Task<string?> SaveDiagnosticPdfAsync(string htmlOutDir, string fileName, byte[]? pdf, CancellationToken ct)
    {
        if (pdf is null || pdf.Length == 0)
            return null;

        try
        {
            Directory.CreateDirectory(htmlOutDir);
            var path = Path.Combine(htmlOutDir, $"{fileName}.pdf");
            await File.WriteAllBytesAsync(path, pdf, ct);
            return path;
        }
        catch
        {
            return null;
        }
    }

    private static string SanitizeDebugName(string value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return "comunicado";

        var invalid = Path.GetInvalidFileNameChars();
        var chars = trimmed.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        var sanitized = new string(chars).Trim();
        return string.IsNullOrWhiteSpace(sanitized) ? "comunicado" : sanitized;
    }

    private static int CountExternalImageSources(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return 0;

        var count = 0;
        foreach (Match match in Regex.Matches(html, @"\bsrc\s*=\s*(?:""([^""]+)""|'([^']+)')", RegexOptions.IgnoreCase))
        {
            var url = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            if (!string.IsNullOrWhiteSpace(url) && !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                count++;
        }

        return count;
    }

    private static int CountDataUriImages(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return 0;

        return Regex.Matches(html, @"\bsrc\s*=\s*[""']data:image/", RegexOptions.IgnoreCase).Count;
    }
}
