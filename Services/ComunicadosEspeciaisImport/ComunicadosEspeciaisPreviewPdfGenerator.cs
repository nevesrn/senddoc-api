using System.Reflection;
using System.Runtime.InteropServices;
using DinkToPdf;
using DinkToPdf.Contracts;
using PdfSharpCore.Pdf;
using SendDoc.Api.Services;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

internal static class ComunicadosEspeciaisPreviewPdfGenerator
{
    private const int MinPdfBytes = 300;
    private const int MinDinkPdfBytes = 3000;

    public static async Task<byte[]?> TryGenerateAsync(
        string html,
        string htmlOutDir,
        string? dinkNativePath,
        bool useDink,
        CancellationToken ct = default,
        IConfiguration? configuration = null)
    {
        if (string.IsNullOrWhiteSpace(html))
            return null;

        html = EnsureHtmlEnvelope(html);
        Directory.CreateDirectory(htmlOutDir);

        if (useDink)
        {
            var timeout = configuration is not null
                ? TimeSpan.FromSeconds(CertificatePdfSupport.ResolveHtmlPdfTimeoutSeconds(configuration, "ComunicadosEspeciaisImport"))
                : TimeSpan.FromSeconds(120);
            var dinkBytes = await TryGenerateWithDinkAsync(html, htmlOutDir, dinkNativePath, timeout, ct);
            if (dinkBytes is { Length: >= MinDinkPdfBytes })
                return dinkBytes;
        }

        return TryGenerateWithHtmlRenderer(html);
    }

    private static byte[]? TryGenerateWithHtmlRenderer(string html)
    {
        try
        {
            Type? genType = null;
            Type? cfgType = null;
            Type? pageSizeType = null;

            foreach (var name in new[]
                     {
                         "HtmlRendererCore.PdfSharpCore.PdfGenerator, HtmlRendererCore.PdfSharpCore",
                         "HtmlRenderer.PdfSharpCore.PdfGenerator, HtmlRendererCore.PdfSharpCore"
                     })
                genType ??= Type.GetType(name, throwOnError: false);

            if (genType is null)
            {
                var asmPath = Path.Combine(AppContext.BaseDirectory, "HtmlRendererCore.PdfSharpCore.dll");
                if (File.Exists(asmPath))
                {
                    try
                    {
                        Assembly.LoadFrom(asmPath);
                        genType = Type.GetType(
                            "HtmlRendererCore.PdfSharpCore.PdfGenerator, HtmlRendererCore.PdfSharpCore",
                            throwOnError: false);
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[ComunicadosPreviewPdf] Falha ao carregar HtmlRendererCore: {ex.Message}");
                    }
                }
            }

            foreach (var name in new[]
                     {
                         "HtmlRendererCore.PdfSharpCore.PdfGenerateConfig, HtmlRendererCore.PdfSharpCore",
                         "HtmlRenderer.PdfSharpCore.PdfGenerateConfig, HtmlRendererCore.PdfSharpCore"
                     })
                cfgType ??= Type.GetType(name, throwOnError: false);

            foreach (var name in new[]
                     {
                         "HtmlRendererCore.PdfSharpCore.PageSize, HtmlRendererCore.PdfSharpCore",
                         "HtmlRenderer.PdfSharpCore.PageSize, HtmlRendererCore.PdfSharpCore"
                     })
                pageSizeType ??= Type.GetType(name, throwOnError: false);

            if (genType is null || cfgType is null)
            {
                Console.Error.WriteLine("[ComunicadosPreviewPdf] HtmlRendererCore.PdfSharpCore nao encontrado.");
                return null;
            }

            var cfg = Activator.CreateInstance(cfgType)!;
            var pageSizeProp = cfgType.GetProperty("PageSize");
            if (pageSizeProp?.CanWrite == true && pageSizeType is not null)
            {
                try { pageSizeProp.SetValue(cfg, Enum.Parse(pageSizeType, "A4")); } catch { }
            }

            foreach (var margin in new[] { "MarginLeft", "MarginRight", "MarginTop", "MarginBottom" })
            {
                var prop = cfgType.GetProperty(margin);
                if (prop?.CanWrite == true)
                {
                    try { prop.SetValue(cfg, 10); } catch { }
                }
            }

            var method = genType.GetMethod(
                          "GeneratePdf",
                          BindingFlags.Public | BindingFlags.Static,
                          binder: null,
                          types: new[] { typeof(string), cfgType },
                          modifiers: null)
                      ?? genType.GetMethod(
                          "GeneratePdf",
                          BindingFlags.Public | BindingFlags.Static,
                          binder: null,
                          types: new[] { typeof(string) },
                          modifiers: null);

            if (method is null)
            {
                Console.Error.WriteLine("[ComunicadosPreviewPdf] GeneratePdf nao encontrado.");
                return null;
            }

            var pdfDoc = method.GetParameters().Length == 2
                ? (PdfDocument)method.Invoke(null, new[] { html, cfg })!
                : (PdfDocument)method.Invoke(null, new object[] { html })!;

            using (pdfDoc)
            {
                using var ms = new MemoryStream();
                pdfDoc.Save(ms);
                var bytes = ms.ToArray();
                if (bytes.Length < MinPdfBytes)
                {
                    Console.Error.WriteLine($"[ComunicadosPreviewPdf] PDF HtmlRenderer muito pequeno ({bytes.Length} bytes).");
                    return null;
                }

                return bytes;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ComunicadosPreviewPdf] Falha HtmlRenderer: {ex.Message}");
            return null;
        }
    }

    private static async Task<byte[]?> TryGenerateWithDinkAsync(
        string html,
        string htmlOutDir,
        string? dinkNativePath,
        TimeSpan timeout,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dinkNativePath) || !CertificatePdfSupport.TryEnsureDinkNativeLoaded(dinkNativePath))
            return null;

        var workDir = CertificatePdfSupport.CreateWorkDirectory(htmlOutDir);
        var sourceHtml = Path.Combine(workDir, $"dink_{Guid.NewGuid():N}.html");
        var outPath = Path.Combine(workDir, $"dink_{Guid.NewGuid():N}.pdf");
        try
        {
            await File.WriteAllTextAsync(sourceHtml, html, ct);

            var doc = new HtmlToPdfDocument
            {
                GlobalSettings = new GlobalSettings
                {
                    ColorMode = ColorMode.Color,
                    Orientation = Orientation.Portrait,
                    PaperSize = PaperKind.A4,
                    Out = outPath,
                    Margins = new MarginSettings { Top = 10, Bottom = 10, Left = 10, Right = 10 }
                }
            };
            doc.Objects.Add(new ObjectSettings
            {
                Page = sourceHtml,
                WebSettings = new WebSettings
                {
                    DefaultEncoding = "utf-8",
                    EnableJavascript = false,
                    LoadImages = true,
                    PrintMediaType = true
                }
            });

            var ok = await CertificatePdfSupport.TryConvertHtmlToPdfAsync(doc, timeout, ct);
            if (!ok || !File.Exists(outPath))
                return null;

            var bytes = await File.ReadAllBytesAsync(outPath, ct);
            return bytes.Length >= MinDinkPdfBytes ? bytes : null;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ComunicadosPreviewPdf] Falha DinkToPdf: {ex.Message}");
            return null;
        }
        finally
        {
            CertificatePdfSupport.TryDeleteWorkDirectory(workDir);
        }
    }

    private static string EnsureHtmlEnvelope(string html)
    {
        if (!html.Contains("charset", StringComparison.OrdinalIgnoreCase))
        {
            html = html.Replace("<head>", "<head><meta charset=\"utf-8\">", StringComparison.OrdinalIgnoreCase);
        }

        var lower = html.TrimStart().ToLowerInvariant();
        if (!lower.Contains("<html") || !lower.Contains("<body"))
        {
            html = "<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head><body>" + html + "</body></html>";
        }

        return html;
    }
}
