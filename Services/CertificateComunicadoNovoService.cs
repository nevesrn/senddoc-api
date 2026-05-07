using DinkToPdf;
using DinkToPdf.Contracts;
using Microsoft.AspNetCore.Mvc;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SendDoc.Api.Services
{

    public interface ICertificateComunicadoNovoService
    {
        // Gera o PDF final (união do certificado + HTML) e retorna bytes
        Task<byte[]?> TryGenerateAsync(Stream jsonStream, CancellationToken ct);
        Task<string?> TryGenerateHtmlPdfAsync(string html, string notificacao, CancellationToken ct);
    }

    // Observação: para renderização do PDF utilizamos PdfSharpCore + HtmlRendererCore.PdfSharpCore
    // dotnet add package PdfSharpCore
    // dotnet add package HtmlRendererCore.PdfSharpCore
    public class CertificateComunicadoNovoService : ICertificateComunicadoNovoService
    {
        private readonly string _formPath;
        private readonly bool _usePsForm;
        private readonly string _gsPath;
        private readonly string _gsArgsTemplate;
        private readonly string _contentRoot;
        private readonly string _webRoot;
        private readonly string _htmlOutDir;
        private readonly string _wkhtmlPath;
        private readonly string _wkhtmlArgs;
        private readonly string _wkhtmlImagePath;
        private readonly bool _useDink;
        private readonly string _dinkNativePath;

        public CertificateComunicadoNovoService(Microsoft.Extensions.Configuration.IConfiguration cfg, Microsoft.AspNetCore.Hosting.IWebHostEnvironment env)
        {
            _contentRoot = env.ContentRootPath;
            _webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");

            string GetCfg(string key, string? fallbackSectionKey = null)
            {
                var v = cfg.GetSection($"CertificadoComunicadoNovo:{key}").Value;
                if (string.IsNullOrWhiteSpace(v) && !string.IsNullOrWhiteSpace(fallbackSectionKey))
                {
                    v = cfg.GetSection($"Certificado:{fallbackSectionKey}").Value;
                }
                return v ?? string.Empty;
            }

            _formPath = GetCfg("FormFile1") != string.Empty
                ? GetCfg("FormFile1")
                : "wwwroot/resources/cert/HAPVIDA_CERTIFICADO - Comunicado Novo.ps";

            _usePsForm = bool.TryParse(GetCfg("UsePsForm", "UsePsForm"), out var b) && b;
            _gsPath = GetCfg("GhostscriptPath", "GhostscriptPath");
            _gsArgsTemplate = GetCfg("GhostscriptArgsTemplate", "GhostscriptArgsTemplate");

            // Diretório de saída do PDF gerado a partir do HTML (secundário)
            _htmlOutDir = GetCfg("HtmlOutDir", "HtmlOutDir");
            if (string.IsNullOrWhiteSpace(_htmlOutDir))
            {
                // Por padrão, salva em wwwroot/resources/cert para fácil inspeção
                _htmlOutDir = Path.Combine(_webRoot, "resources", "cert");
            }
            try { Directory.CreateDirectory(_htmlOutDir); } catch { }

            // Config DinkToPdf
            _useDink = bool.TryParse(GetCfg("DinkToPdf:Enabled", "DinkToPdf:Enabled"), out var dink) ? dink : false;
            var nativePathCfg = GetCfg("DinkToPdf:NativePath", "DinkToPdf:NativePath");
            if (string.IsNullOrWhiteSpace(nativePathCfg))
            {
                nativePathCfg = Path.Combine(_webRoot, "tools", "wkhtmltox", RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win64" : "linux-x64");
            }
            // Resolve caminho relativo para absoluto
            var nativeNorm = nativePathCfg.Replace('/', Path.DirectorySeparatorChar).Replace("\\\\", "\\");
            _dinkNativePath = Path.IsPathRooted(nativeNorm)
                ? nativeNorm
                : Path.Combine(_contentRoot, nativeNorm);

            // Caminho opcional para wkhtmltopdf (fallback mais fiel ao HTML direto)
            _wkhtmlPath = GetCfg("WkhtmlToPdfPath", "WkhtmlToPdfPath");
            if (string.IsNullOrWhiteSpace(_wkhtmlPath))
            {
                var localWk = Path.Combine(_webRoot, "tools", "wkhtmltopdf", "wkhtmltopdf.exe");
                if (File.Exists(localWk)) _wkhtmlPath = localWk;
            }
            // Argumentos wkhtmltopdf (configuráveis)
            _wkhtmlArgs = GetCfg("WkhtmlArgs", "WkhtmlArgs");
            if (string.IsNullOrWhiteSpace(_wkhtmlArgs))
            {
                _wkhtmlArgs = "--quiet --enable-local-file-access --encoding utf-8 --page-size A4 --dpi 96 --print-media-type --disable-smart-shrinking --viewport-size 1280x1024 --javascript-delay 3000";
            }

            // Caminho opcional para wkhtmltoimage (fallback para desenhar como imagem)
            // Caminho opcional para wkhtmltoimage (fallback para desenhar como imagem)
            _wkhtmlImagePath = GetCfg("WkhtmlToImagePath", "WkhtmlToImagePath");
            if (string.IsNullOrWhiteSpace(_wkhtmlImagePath))
            {
                var arch = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win64" : "linux-x64";
                // Prefer�ncias: wwwroot/tools/wkhtmltox/win64/wkhtmltoimage.exe -> wwwroot/tools/wkhtmltopdf/wkhtmltoimage.exe -> contentRoot/tools/wkhtmltox/win64/wkhtmltoimage.exe
                var candWebTox = Path.Combine(_webRoot, "tools", "wkhtmltox", arch, "wkhtmltoimage.exe");
                var candWebPdf = Path.Combine(_webRoot, "tools", "wkhtmltopdf", "wkhtmltoimage.exe");
                var candContentTox = Path.Combine(_contentRoot, "tools", "wkhtmltox", arch, "wkhtmltoimage.exe");
                if (File.Exists(candWebTox)) _wkhtmlImagePath = candWebTox;
                else if (File.Exists(candWebPdf)) _wkhtmlImagePath = candWebPdf;
                else if (File.Exists(candContentTox)) _wkhtmlImagePath = candContentTox;
            }
        }

        private byte[] TryReplacePage4WithExternalPdfByImport(byte[] basePdf, string externalPdfPath)
        {
            try
            {
                using var baseMs = new MemoryStream(basePdf);
                var baseDoc = PdfReader.Open(baseMs, PdfDocumentOpenMode.Import);
                var outDoc = new PdfDocument();

                int baseCount = baseDoc.PageCount;
                // Copia páginas 1..3
                for (int i = 0; i < Math.Min(3, baseCount); i++)
                    outDoc.AddPage(baseDoc.Pages[i]);

                // Adiciona a primeira página do PDF externo como nova página 4
                if (!File.Exists(externalPdfPath)) return basePdf;
                var extDoc = PdfReader.Open(externalPdfPath, PdfDocumentOpenMode.Import);
                if (extDoc.PageCount > 0)
                {
                    outDoc.AddPage(extDoc.Pages[0]);
                }
                else
                {
                    var blank = outDoc.AddPage();
                    if (baseCount >= 4)
                    {
                        blank.Width = baseDoc.Pages[3].Width;
                        blank.Height = baseDoc.Pages[3].Height;
                    }
                }

                // Copia páginas restantes após a página 4
                for (int i = 4; i < baseCount; i++)
                    outDoc.AddPage(baseDoc.Pages[i]);

                using var outMs = new MemoryStream();
                outDoc.Save(outMs);
                return outMs.ToArray();
            }
            catch
            {
                return basePdf;
            }
        }

        private async Task<byte[]> TryMergeHtmlIntoPdfScaledAsync(byte[] basePdf, string html, CancellationToken ct)
        {
            try
            {
                // Gerar PNG do HTML
                var png = await TryRunWkhtmlToImageAsync(html, ct);
                if (string.IsNullOrWhiteSpace(png) || !File.Exists(png))
                {
                    Console.Error.WriteLine("[MergeHtml/Image] Falha ao gerar PNG do HTML. Mantendo PDF base.");
                    return basePdf;
                }

                // Overlay do PNG na p�gina 4 usando iText7 (evita bug do PdfSharpCore)
                using var inMs = new MemoryStream(basePdf);
                using var reader = new iText.Kernel.Pdf.PdfReader(inMs);
                using var outMs = new MemoryStream();
                using (var pdfDoc = new iText.Kernel.Pdf.PdfDocument(reader, new iText.Kernel.Pdf.PdfWriter(outMs)))
                {
                    while (pdfDoc.GetNumberOfPages() < 4) pdfDoc.AddNewPage();
                    var page = pdfDoc.GetPage(4);
                    var ps = page.GetPageSize();
                    float pw = ps.GetWidth();
                    float ph = ps.GetHeight();

                    double scale = 0.7;
                    float destW = (float)(pw * scale);
                    float destH = (float)(ph * scale);
                    float posX = (pw - destW) / 2f;
                    // Ajuste vertical: descer 40 mm, subir 15 mm, e descer mais 4 mm
                    float mm40 = 40f * 72f / 25.4f; // 40 mm
                    float mm15 = 15f * 72f / 25.4f; // 15 mm
                    float mm04 =  4f * 72f / 25.4f; // 4  mm
                    float posY = (ph - destH) / 2f - mm40 + mm15 - mm04;

                    var imgData = iText.IO.Image.ImageDataFactory.Create(png);
                    using (var layout = new iText.Layout.Document(pdfDoc))
                    {
                        var img = new iText.Layout.Element.Image(imgData)
                            .ScaleAbsolute(destW, destH)
                            .SetFixedPosition(4, posX, posY);
                        layout.Add(img);
                    }
                }
                return outMs.ToArray();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[MergeHtml/Image] Erro: {ex.Message}");
                return basePdf;
            }        }

        private byte[] TryReplacePage4WithExternalPdfIText(byte[] basePdf, string externalPdfPath)
        {
            try
            {
                using var baseStream = new MemoryStream(basePdf);
                using var reader = new iText.Kernel.Pdf.PdfReader(baseStream);
                using var outMs = new MemoryStream();
                using (var baseDoc = new iText.Kernel.Pdf.PdfDocument(reader))
                using (var extDoc  = new iText.Kernel.Pdf.PdfDocument(new iText.Kernel.Pdf.PdfReader(externalPdfPath)))
                using (var outDoc  = new iText.Kernel.Pdf.PdfDocument(new iText.Kernel.Pdf.PdfWriter(outMs)))
                {
                    int n = baseDoc.GetNumberOfPages();
                    if (n >= 1) baseDoc.CopyPagesTo(1, Math.Min(3, n), outDoc);
                    if (extDoc.GetNumberOfPages() >= 1) extDoc.CopyPagesTo(1, 1, outDoc); else outDoc.AddNewPage();
                    if (n >= 5) baseDoc.CopyPagesTo(5, n, outDoc);
                }
                return outMs.ToArray();
            }
            catch
            {
                return basePdf;
            }
        }

        private byte[] TryReplacePage4WithExternalPdf(byte[] basePdf, string externalPdfPath)
        {
            try
            {
                // Abre o PDF base em modo Modify e desenha o PDF externo diretamente na página 4
                using var ms = new MemoryStream();
                ms.Write(basePdf, 0, basePdf.Length);
                ms.Position = 0;
                var doc = PdfReader.Open(ms, PdfDocumentOpenMode.Modify);
                // Garante que exista página 4
                while (doc.PageCount < 4) doc.AddPage();
                var page4 = doc.Pages[3];
                var gfx = PdfSharpCore.Drawing.XGraphics.FromPdfPage(page4);
                var form = PdfSharpCore.Drawing.XPdfForm.FromFile(externalPdfPath);
                try { form.PageNumber = 1; } catch { }
                gfx.DrawImage(form, 0, 0, page4.Width, page4.Height);

                using var outMs = new MemoryStream();
                doc.Save(outMs, false);
                return outMs.ToArray();
            }
            catch
            {
                return basePdf;
            }
        }

        /// <summary>
        /// Gera um PDF standalone a partir de HTML e retorna o caminho do arquivo.
        /// Tenta HtmlRendererCore.PdfSharpCore (vários namespaces conhecidos). Se não conseguir, cria um PDF placeholder.
        /// </summary>
        public async Task<string?> TryGenerateHtmlPdfAsync(string html, string notificacao, CancellationToken ct)
        {
            try
            {
                // Garante meta charset UTF-8
                string htmlCompleto = html ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(htmlCompleto) && htmlCompleto.IndexOf("charset=\"utf-8\"", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    htmlCompleto = htmlCompleto.Replace("<head>", "<head><meta charset=\"utf-8\">", StringComparison.OrdinalIgnoreCase);
                }
                // Se vier fragmento sem <html> ou <body>, envelopa para garantir renderização
                var lower = htmlCompleto.TrimStart().ToLowerInvariant();
                if (!lower.Contains("<html") || !lower.Contains("<body"))
                {
                    htmlCompleto = "<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head><body>" + htmlCompleto + "</body></html>";
                }

                var fileName = (notificacao ?? "html").Trim();
                if (string.IsNullOrWhiteSpace(fileName)) fileName = "html";
                var outPath = Path.Combine(_htmlOutDir, fileName + ".pdf");
                if (File.Exists(outPath))
                {
                    try { File.Delete(outPath); } catch { }
                }

                // Tenta DinkToPdf primeiro (equivalente ao seu desktop)
                if (_useDink)
                {
                    var dink = await TryGenerateHtmlPdfWithDinkAsync(htmlCompleto, notificacao, outPath, ct);
                    if (dink)
                    {
                        try { File.Copy(outPath, Path.Combine(_htmlOutDir, "last_html_dink.pdf"), overwrite: true); } catch { }
                        return outPath;
                    }
                }

                // Tenta resolver tipos de várias libs/nomes conhecidos (HtmlRenderer)
                Type? genType = null, cfgType = null, pageSizeType = null;
                string[] genCandidates = new[]
                {
                    "HtmlRendererCore.PdfSharpCore.PdfGenerator, HtmlRendererCore.PdfSharpCore",
                    "HtmlRenderer.PdfSharpCore.PdfGenerator, HtmlRendererCore.PdfSharpCore",
                    "TheArtOfDev.HtmlRenderer.PdfSharp.PdfGenerator, HtmlRenderer.PdfSharp"
                };
                string[] cfgCandidates = new[]
                {
                    "HtmlRendererCore.PdfSharpCore.PdfGenerateConfig, HtmlRendererCore.PdfSharpCore",
                    "HtmlRenderer.PdfSharpCore.PdfGenerateConfig, HtmlRendererCore.PdfSharpCore",
                    "TheArtOfDev.HtmlRenderer.PdfSharp.PdfGenerateConfig, HtmlRenderer.PdfSharp"
                };
                string[] pageSizeCandidates = new[]
                {
                    "HtmlRendererCore.PdfSharpCore.PageSize, HtmlRendererCore.PdfSharpCore",
                    "HtmlRenderer.PdfSharpCore.PageSize, HtmlRendererCore.PdfSharpCore",
                    "TheArtOfDev.HtmlRenderer.PdfSharp.PdfPageSize, HtmlRenderer.PdfSharp"
                };
                foreach (var n in genCandidates) { genType ??= Type.GetType(n, throwOnError: false); }
                foreach (var n in cfgCandidates) { cfgType ??= Type.GetType(n, throwOnError: false); }
                foreach (var n in pageSizeCandidates) { pageSizeType ??= Type.GetType(n, throwOnError: false); }
                if (genType == null || cfgType == null)
                {
                    Console.Error.WriteLine("[HtmlPdf] Gerador HtmlRenderer não encontrado em runtime. Tentando wkhtmltopdf...");
                    // tenta wkhtmltopdf
                    var ok = await TryRunWkhtmlToPdfAsync(htmlCompleto, outPath, ct);
                    if (ok) return outPath;
                    // Fallback final: placeholder mínimo
                    var ph = new PdfDocument();
                    ph.AddPage();
                    ph.Save(outPath);
                    return outPath;
                }

                object cfg = Activator.CreateInstance(cfgType)!;
                var psProp = cfgType.GetProperty("PageSize");
                if (psProp != null && psProp.CanWrite && pageSizeType != null)
                {
                    try { var a4 = Enum.Parse(pageSizeType, "A4"); psProp.SetValue(cfg, a4); } catch { }
                }
                var marginProps = new[] { "MarginLeft", "MarginRight", "MarginTop", "MarginBottom" };
                foreach (var m in marginProps)
                {
                    var p = cfgType.GetProperty(m);
                    if (p != null && p.CanWrite)
                    {
                        try { p.SetValue(cfg, 20); } catch { }
                    }
                }

                // Procura um método GeneratePdf compatível
                var method = genType.GetMethod("GeneratePdf", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static, new Type[] { typeof(string), cfgType })
                             ?? genType.GetMethod("GeneratePdf", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static, new Type[] { typeof(string) });
                if (method == null)
                {
                    Console.Error.WriteLine("[HtmlPdf] Método GeneratePdf não encontrado. Tentando wkhtmltopdf...");
                    var ok = await TryRunWkhtmlToPdfAsync(htmlCompleto, outPath, ct);
                    if (ok) return outPath;
                    // Placeholder simples
                    var ph = new PdfDocument();
                    ph.AddPage();
                    ph.Save(outPath);
                    return outPath;
                }

                PdfDocument pdfDoc;
                if (method.GetParameters().Length == 2)
                {
                    pdfDoc = (PdfDocument)method.Invoke(null, new object[] { htmlCompleto, cfg })!;
                }
                else
                {
                    pdfDoc = (PdfDocument)method.Invoke(null, new object[] { htmlCompleto })!;
                }
                // Salva cópia do HTML puro para inspeção
                try
                {
                    var htmlPath = Path.ChangeExtension(outPath, ".html");
                    await File.WriteAllTextAsync(htmlPath, htmlCompleto, ct);
                }
                catch { }

                // Salva no caminho de saída
                pdfDoc.Save(outPath);
                // Cópia debug para identificar engine
                try
                {
                    File.Copy(outPath, Path.Combine(_htmlOutDir, "last_html_renderer.pdf"), overwrite: true);
                }
                catch { }
                try
                {
                    var fi = new FileInfo(outPath);
                    Console.WriteLine($"[HtmlPdf] Gerado em '{outPath}' ({fi.Length} bytes)");
                }
                catch { }
                await Task.CompletedTask;
                // Se o arquivo gerado estiver com tamanho muito pequeno, tenta fallback via wkhtmltopdf (se disponível)
                try
                {
                    var fi = new FileInfo(outPath);
                    if (fi.Length < 1024 && !string.IsNullOrWhiteSpace(_wkhtmlPath) && File.Exists(_wkhtmlPath))
                    {
                        Console.Error.WriteLine($"[HtmlPdf] Arquivo pequeno ({fi.Length} bytes). Tentando fallback com wkhtmltopdf em '{_wkhtmlPath}'.");
                        var ok = await TryRunWkhtmlToPdfAsync(htmlCompleto, outPath, ct);
                        if (ok)
                        {
                            Console.WriteLine("[HtmlPdf] Fallback wkhtmltopdf gerou PDF com sucesso.");
                        }
                    }
                }
                catch { }
                return outPath;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[HtmlPdf] Falha ao gerar PDF do HTML: {ex.Message}");
                return null;
            }
        }

        private bool TryLoadDinkNative()
        {
            try
            {
                var libName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "libwkhtmltox.dll" : "libwkhtmltox.so";
                var dllPath = Path.Combine(_dinkNativePath, libName);
                if (!File.Exists(dllPath))
                {
                    Console.Error.WriteLine($"[DinkToPdf] Nativo não encontrado: {dllPath}");
                    return false;
                }
                NativeLibrary.Load(dllPath);
                return true;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[DinkToPdf] Falha ao carregar nativo: {ex.Message}");
                return false;
            }
        }

        private async Task<bool> TryGenerateHtmlPdfWithDinkAsync(string htmlCompleto, string notificacao, string outPath, CancellationToken ct)
        {
            try
            {
                if (!TryLoadDinkNative()) return false;
                // Evita arquivo anterior
                try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }

                // Usa DinkToPdf (igual ao desktop)
                // Salva HTML em arquivo e usa via Page (mais estável que HtmlContent)
                var sourceHtml = Path.Combine(_htmlOutDir, $"last_html_dink_source.html");
                await File.WriteAllTextAsync(sourceHtml, htmlCompleto, ct);

                var doc = new DinkToPdf.HtmlToPdfDocument
                {
                    GlobalSettings = new DinkToPdf.GlobalSettings
                    {
                        ColorMode = DinkToPdf.ColorMode.Color,
                        Orientation = DinkToPdf.Orientation.Portrait,
                        PaperSize = DinkToPdf.PaperKind.A4,
                        Out = outPath,
                        Margins = new DinkToPdf.MarginSettings { Top = 10, Bottom = 10, Left = 10, Right = 10 }
                    }
                };
                var obj = new DinkToPdf.ObjectSettings
                {
                    // Usar Page com arquivo local em vez de HtmlContent evita alguns casos de página em branco
                    Page = sourceHtml,
                    WebSettings = new DinkToPdf.WebSettings
                    {
                        DefaultEncoding = "utf-8",
                        EnableJavascript = true,
                        LoadImages = true,
                        PrintMediaType = true
                    }
                };
                doc.Objects.Add(obj);

                var converter = new DinkToPdf.SynchronizedConverter(new DinkToPdf.PdfTools());
                var convertTask = Task.Run(() => converter.Convert(doc), ct);
                var timeout = TimeSpan.FromSeconds(30);
                var completed = await Task.WhenAny(convertTask, Task.Delay(timeout, ct)) == convertTask;
                if (!completed)
                {
                    Console.Error.WriteLine("[DinkToPdf] Timeout na conversão (30s). Abortando e seguindo fallback.");
                    return false;
                }

                var ok = File.Exists(outPath) && new FileInfo(outPath).Length > 0;
                if (!ok) Console.Error.WriteLine("[DinkToPdf] Converter executou mas arquivo vazio.");
                return ok;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[DinkToPdf] Erro: {ex.Message}");
                return false;
            }
        }

        private async Task<bool> TryRunWkhtmlToPdfAsync(string htmlContent, string outPath, CancellationToken ct)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(_wkhtmlPath) || !File.Exists(_wkhtmlPath)) return false;

                var tempHtml = Path.Combine(_htmlOutDir, $"tmp_{Guid.NewGuid():N}.html");
                await File.WriteAllTextAsync(tempHtml, htmlContent, ct);

                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = _wkhtmlPath,
                    Arguments = $"{_wkhtmlArgs} \"{tempHtml}\" \"{outPath}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                var p = System.Diagnostics.Process.Start(psi);
                if (p == null) return false;
                var timeout = TimeSpan.FromSeconds(30);
                var exited = await Task.WhenAny(p.WaitForExitAsync(ct), Task.Delay(timeout, ct)) != null && p.HasExited;
                if (!exited)
                {
                    try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                    Console.Error.WriteLine("[wkhtmltopdf] Timeout (30s). Encerrado.");
                    return false;
                }
                var stderr = await p.StandardError.ReadToEndAsync();
                if (!string.IsNullOrWhiteSpace(stderr)) Console.Error.WriteLine("[wkhtmltopdf][STDERR] " + stderr);
                var ok = p.ExitCode == 0 && File.Exists(outPath) && new FileInfo(outPath).Length > 0;
                // Copia debug + log
                try
                {
                    if (ok)
                    {
                        File.Copy(outPath, Path.Combine(_htmlOutDir, "last_html_wk.pdf"), overwrite: true);
                    }
                    var logPath = Path.Combine(_htmlOutDir, "last_html_wk.log.txt");
                    await File.WriteAllTextAsync(logPath, $"ExitCode={p.ExitCode}\nArgs={psi.Arguments}\nPath={_wkhtmlPath}\nOK={ok}\n", ct);
                }
                catch { }
                try { File.Delete(tempHtml); } catch { }
                return ok;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[wkhtmltopdf] Erro: {ex.Message}");
                return false;
            }
        }

        private async Task<string?> TryRunWkhtmlToImageAsync(string htmlContent, CancellationToken ct)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(_wkhtmlImagePath) || !File.Exists(_wkhtmlImagePath)) return null;

                var htmlTemp = Path.Combine(_htmlOutDir, $"img_{Guid.NewGuid():N}.html");
                var outPng = Path.Combine(_htmlOutDir, "last_html.png");
                // Garante UTF-8 no HTML (meta + envelope se necessário)
                string htmlUtf8 = htmlContent ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(htmlUtf8) && htmlUtf8.IndexOf("charset=\"utf-8\"", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    htmlUtf8 = htmlUtf8.Replace("<head>", "<head><meta charset=\"utf-8\">", StringComparison.OrdinalIgnoreCase);
                }
                var lower = htmlUtf8.TrimStart().ToLowerInvariant();
                if (!lower.Contains("<html") || !lower.Contains("<body"))
                {
                    htmlUtf8 = "<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head><body>" + htmlUtf8 + "</body></html>";
                }
                await File.WriteAllTextAsync(htmlTemp, htmlUtf8, ct);

                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = _wkhtmlImagePath,
                    Arguments = $"--quiet --enable-local-file-access --encoding utf-8 --quality 90 \"{htmlTemp}\" \"{outPng}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                var p = System.Diagnostics.Process.Start(psi);
                if (p == null) return null;
                var timeout = TimeSpan.FromSeconds(30);
                var exited = await Task.WhenAny(p.WaitForExitAsync(ct), Task.Delay(timeout, ct)) != null && p.HasExited;
                if (!exited)
                {
                    try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                    Console.Error.WriteLine("[wkhtmltoimage] Timeout (30s). Encerrado.");
                    return null;
                }
                var stderr = await p.StandardError.ReadToEndAsync();
                if (!string.IsNullOrWhiteSpace(stderr)) Console.Error.WriteLine("[wkhtmltoimage][STDERR] " + stderr);
                var ok = p.ExitCode == 0 && File.Exists(outPng) && new FileInfo(outPng).Length > 0;
                try { File.Delete(htmlTemp); } catch { }
                return ok ? outPng : null;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[wkhtmltoimage] Erro: {ex.Message}");
                return null;
            }
        }

         public async Task<byte[]?> TryGenerateAsync(Stream jsonStream, CancellationToken ct)
        {
            try
            {
                using var doc = await JsonDocument.ParseAsync(jsonStream, cancellationToken: ct);

                var root = doc.RootElement;
                var notif = root.TryGetProperty("notificacao", out var n) ? n : root;
                var pers0 = (notif.ValueKind == JsonValueKind.Object && notif.TryGetProperty("personalizations", out var p) && p.ValueKind == JsonValueKind.Array && p.GetArrayLength() > 0)
                    ? p[0]
                    : default;
                var data = (pers0.ValueKind == JsonValueKind.Object && pers0.TryGetProperty("dynamic_template_data", out var d)) ? d : default;

                string codigo = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("codigo", out var c01) ? c01.GetString() ?? string.Empty : string.Empty;
                string email = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("email", out var em) ? em.GetString() ?? string.Empty : string.Empty;
                string html = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("HTML", out var h) ? h.GetString() ?? string.Empty : string.Empty;

                string name = string.Empty;
                if (pers0.ValueKind == JsonValueKind.Object && pers0.TryGetProperty("to", out var toArr) && toArr.ValueKind == JsonValueKind.Array && toArr.GetArrayLength() > 0)
                {
                    var t0 = toArr[0];
                    if (t0.ValueKind == JsonValueKind.Object && t0.TryGetProperty("name", out var nm))
                    {
                        name = nm.GetString() ?? string.Empty;
                    }
                }
                // Dump de apoio: grava sempre o último HTML e tenta gerar um PDF secundário para inspeção
                try
                {
                    if (!string.IsNullOrWhiteSpace(html))
                    {
                        var lastHtml = Path.Combine(_htmlOutDir, "last_html_hash.html");
                        await File.WriteAllTextAsync(lastHtml, html, ct);
                        // tenta gerar e sobrescrever last_html.pdf independente do merge
                        var lastPdf = await TryGenerateHtmlPdfAsync(html, "last_html_hash", ct);
                        if (!string.IsNullOrWhiteSpace(lastPdf))
                        {
                            var fixedPdf = Path.Combine(_htmlOutDir, "last_html_hash.pdf");
                            if (!string.Equals(lastPdf, fixedPdf, StringComparison.OrdinalIgnoreCase))
                            {
                                try { File.Copy(lastPdf, fixedPdf, overwrite: true); } catch { }
                            }
                        }
                    }
                }
                catch { }

                // Eventos: pega o mais antigo delivered e open
                JsonElement? delivered = null;
                JsonElement? opened = null;
                long tsDelivered = long.MaxValue;
                long tsOpen = long.MaxValue;

                if (root.TryGetProperty("eventos", out var eventos) && eventos.ValueKind == JsonValueKind.Array)
                {
                    foreach (var e in eventos.EnumerateArray())
                    {
                        if (!e.TryGetProperty("timestamp", out var tsProp) || tsProp.ValueKind != JsonValueKind.Number) continue;
                        long ts = tsProp.TryGetInt64(out var l) ? l : 0;
                        var tipo = e.TryGetProperty("event", out var ev) ? ev.GetString()?.ToLowerInvariant() : null;
                        if (tipo == "delivered" && ts < tsDelivered) { delivered = e; tsDelivered = ts; }
                        if (tipo == "open" && ts < tsOpen) { opened = e; tsOpen = ts; }
                    }
                }

                var emailDeliveryFailed = !delivered.HasValue;

                // Timestamp block (if present)
                string ts_timestamp = string.Empty, ts_policy = string.Empty, ts_serialNumber = string.Empty,
                       ts_info = string.Empty, ts_hashAlgo = string.Empty, ts_hash = string.Empty, ts_stamp = string.Empty;
                if (root.TryGetProperty("timestamp", out var tsObj) && tsObj.ValueKind == JsonValueKind.Object)
                {
                    ts_timestamp   = TryGetString(tsObj, "timestamp");
                    ts_policy      = TryGetString(tsObj, "policy");
                    ts_serialNumber= TryGetString(tsObj, "serialNumber");
                    ts_info        = TryGetString(tsObj, "timestampAuthorityInfo");
                    ts_hashAlgo    = TryGetString(tsObj, "hashAlgorithm");
                    ts_hash        = TryGetString(tsObj, "hash");
                    ts_stamp       = TryGetString(tsObj, "stamp");
                }

                // Monta conteúdo do .cert (como no VB)
                var cert = new StringBuilder();
                cert.AppendLine("11NTHP");
                cert.AppendLine($"  {codigo}");
                cert.AppendLine($"  {email}");
                cert.AppendLine($"  Fortaleza, {DateTime.Now:dd 'de' MMMM 'de' yyyy}");

                string fromName = string.Empty;
                string fromEmail = string.Empty;

                if (notif.ValueKind == JsonValueKind.Object &&
                    notif.TryGetProperty("from", out var from) &&
                    from.ValueKind == JsonValueKind.Object)
                {
                    if (from.TryGetProperty("name", out var fn))
                        fromName = fn.GetString() ?? string.Empty;

                    if (from.TryGetProperty("email", out var fe))
                        fromEmail = fe.GetString() ?? string.Empty;
                }

                cert.AppendLine($"  {fromName}");
                cert.AppendLine($"  {fromEmail}");

                if (delivered.HasValue)
                {
                    var e = delivered.Value;
                    cert.AppendLine("41");
                    cert.AppendLine($"  {TryGetString(e, "X_Id_Message")}");
                    cert.AppendLine($"  {TryGetString(e, "email")}");
                    var tsUnix = TryGetLong(e, "timestamp");
                    var dt = DateTimeOffset.FromUnixTimeSeconds(tsUnix).ToOffset(TimeSpan.FromHours(-3));
                    cert.AppendLine($"  {dt:dd/MM/yyyy, HH:mm:ss} GMT-03:00");
                    cert.AppendLine($"  {TryGetString(e, "ip")}");
                    cert.AppendLine($"  {TryGetString(e, "event")}");
                    cert.AppendLine($"  {TryGetString(e, "sg_message_id")}");
                    cert.AppendLine($"  {TryGetString(e, "sg_template_id")}");
                    cert.AppendLine("  COMUNICADO_ESPECIAL");
                    cert.AppendLine("  ");
                    cert.AppendLine($"  {TryGetString(e, "response")}");
                }
                else
                {
                    cert.AppendLine("41");
                    cert.AppendLine($"  {ExtractHashFromCodigo(codigo)}");
                    cert.AppendLine("  ");
                    cert.AppendLine("  Insucesso na entrega de email");
                }

                // Bloco 51 (open)
                cert.AppendLine("51");
                if (opened.HasValue)
                {
                    var e = opened.Value;
                    cert.AppendLine($"  {TryGetString(e, "X_Id_Message")}");
                    cert.AppendLine($"  {TryGetString(e, "email")}");
                    var tsUnix = TryGetLong(e, "timestamp");
                    var dt = DateTimeOffset.FromUnixTimeSeconds(tsUnix).ToOffset(TimeSpan.FromHours(-3));
                    cert.AppendLine($"  {dt:dd/MM/yyyy, HH:mm:ss} GMT-03:00");
                    cert.AppendLine($"  {TryGetString(e, "ip")}");
                    cert.AppendLine("  OPEN");
                    cert.AppendLine($"  {TryGetString(e, "sg_message_id")}");
                    cert.AppendLine($"  {TryGetString(e, "sg_template_id")}");
                    cert.AppendLine("  COMUNICADO_ESPECIAL");
                    cert.AppendLine($"  {TryGetString(e, "useragent")}");
                }
                else
                {
                    cert.AppendLine("  ");
                }

                cert.AppendLine("61");
                cert.AppendLine($"  timestamp: {ts_timestamp}");
                cert.AppendLine($"  policy: {ts_policy}");
                cert.AppendLine($"  serialNumber: {ts_serialNumber}");
                cert.AppendLine($"  timestampAuthorityInfo: {ts_info}");
                cert.AppendLine($"  hashAlgorithm: {ts_hashAlgo}");
                cert.AppendLine($"  hash: {ts_hash}");
                cert.AppendLine($"  stamp: {ts_stamp}");

                //ver texto gerado
                string certText = cert.ToString();

                var debugTxt = Path.Combine(_htmlOutDir, "debug_cert.txt");
                await File.WriteAllTextAsync(debugTxt, certText, Encoding.UTF8, ct);

                byte[]? pdfBytes = null;
                var formFullPath = ResolvePath(_formPath);
                var gsFullPath = ResolvePath(_gsPath, expandEnv: true);
                if (!File.Exists(gsFullPath))
                {
                    var localGs = Path.Combine(_webRoot, "tools", "gs", "gswin64c.exe");
                    if (File.Exists(localGs)) gsFullPath = localGs;
                }
                if (_usePsForm && File.Exists(formFullPath))
                {
                    // Gera arquivo .cert temporário e tenta converter via Ghostscript (se configurado)
                    var tempDir = Path.Combine(Path.GetTempPath(), "senddoc-cert");
                    Directory.CreateDirectory(tempDir);
                    var certTxt = Path.Combine(tempDir, $"cert_{Guid.NewGuid():N}.cert");
                    var outPdf  = Path.Combine(tempDir, $"cert_{Guid.NewGuid():N}.pdf");
                    await File.WriteAllTextAsync(certTxt, cert.ToString(), ct);

                    var ok = await TryConvertPsWithGhostscriptAsync(formFullPath, certTxt, outPdf, gsFullPath, ct);
                    if (ok && File.Exists(outPdf))
                    {
                        var baseBytes = await File.ReadAllBytesAsync(outPdf, ct);
                        try { File.Copy(outPdf, Path.Combine(_htmlOutDir, "last_ps_hash.pdf"), overwrite: true); } catch { }
                        // Se houver HTML, mescla na página 4
                        pdfBytes = string.IsNullOrWhiteSpace(html)
                            ? baseBytes
                            : await TryMergeHtmlIntoPdfScaledAsync(baseBytes, html, ct);
                    }
                }

                // Fallback: monta PDF com PdfSharpCore
                pdfBytes ??= BuildPdf(cert.ToString(), html);
                // Se houver HTML, ainda assim tenta inserir na página 4 via PDF secundário (Dink/wkhtml)
                if (!string.IsNullOrWhiteSpace(html) && pdfBytes is not null)
                {
                    pdfBytes = await TryMergeHtmlIntoPdfScaledAsync(pdfBytes, html, ct);
                }

                if (emailDeliveryFailed && pdfBytes is not null)
                {
                    pdfBytes = TryRemovePdfPage(pdfBytes, 3);
                }

                return pdfBytes;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[CertificateComunicadoNovoService] Erro ao gerar certificado: {ex.Message}\n{ex}");
                return null;
            }
        }

        private static byte[] TryRemovePdfPage(byte[] pdfBytes, int pageNumber)
        {
            try
            {
                using var input = new MemoryStream(pdfBytes);
                using var reader = new iText.Kernel.Pdf.PdfReader(input);
                using var output = new MemoryStream();
                using (var pdf = new iText.Kernel.Pdf.PdfDocument(reader, new iText.Kernel.Pdf.PdfWriter(output)))
                {
                    if (pageNumber >= 1 && pageNumber <= pdf.GetNumberOfPages())
                    {
                        pdf.RemovePage(pageNumber);
                    }
                }
                return output.ToArray();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[CertificateComunicadoNovoService] Falha ao remover pagina {pageNumber}: {ex.Message}");
                return pdfBytes;
            }
        }
        private static string TryGetString(JsonElement obj, string name)
        {
            return obj.TryGetProperty(name, out var v) ? (v.ValueKind == JsonValueKind.String ? (v.GetString() ?? string.Empty) : v.ToString()) : string.Empty;
        }

        private static long TryGetLong(JsonElement obj, string name)
        {
            return obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l : 0L;
        }

        private static string ExtractHashFromCodigo(string codigo)
        {
            var value = (codigo ?? string.Empty).Trim();
            var match = Regex.Match(value, "[0-9a-fA-F]{32}");
            return match.Success ? match.Value : value;
        }
        private static string[] ExtractCarteiras(string campo07)
        {
            if (string.IsNullOrWhiteSpace(campo07)) return Array.Empty<string>();
            var matches = Regex.Matches(campo07, "<td>([^<]*)</td>");
            var list = matches.Cast<Match>().Select(m => m.Groups[1].Value).ToList();
            // Replica a regra: de i=2 até fim, step 5, pega primeira palavra
            var result = list.Where((val, idx) => idx >= 2 && (idx - 2) % 5 == 0)
                             .Select(v => v.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty)
                             .Where(s => !string.IsNullOrWhiteSpace(s))
                             .ToArray();
            return result;
        }

        private static byte[] BuildPdf(string certText, string html)
        {
            // Geração com PdfSharpCore + HtmlRendererCore.PdfSharpCore
            var doc = new PdfSharpCore.Pdf.PdfDocument();

            // Gera 4 páginas: nas 3 primeiras imprimimos o conteúdo .cert (distribuído),
            // e a 4ª recebe o HTML renderizado.
            for (int i = 0; i < 4; i++) doc.AddPage();

            var page0 = doc.Pages[0];
            var gfx0 = PdfSharpCore.Drawing.XGraphics.FromPdfPage(page0);
            PdfSharpCore.Drawing.XFont font;
            try { font = new PdfSharpCore.Drawing.XFont("Arial", 10); }
            catch { font = new PdfSharpCore.Drawing.XFont("Helvetica", 10); }

            // Escreve o .cert (texto) nas páginas 1-3 com quebra a cada ~60 linhas
            var lines = certText.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
            int pageIndex = 0;
            int y = 40;
            int count = 0;
            foreach (var line in lines)
            {
                if (count > 0 && count % 60 == 0)
                {
                    pageIndex = Math.Min(pageIndex + 1, 2);
                    var page = doc.Pages[pageIndex];
                    gfx0 = PdfSharpCore.Drawing.XGraphics.FromPdfPage(page);
                    y = 40;
                }
                gfx0.DrawString(line, font, PdfSharpCore.Drawing.XBrushes.Black, new PdfSharpCore.Drawing.XPoint(40, y));
                y += 12;
                count++;
            }

            // Página 4: renderiza HTML com HtmlRenderer
            if (!string.IsNullOrWhiteSpace(html))
            {
                var page4 = doc.Pages[3];
                var gfx4 = PdfSharpCore.Drawing.XGraphics.FromPdfPage(page4);

                // Renderiza direto na área centralizada
                double scale = 0.7;
                double offsetY = 100;
                double widthPt = page4.Width.Point * scale - 80;
                double posX = (page4.Width.Point - widthPt) / 2;
                double posY = (page4.Height.Point - page4.Height.Point * scale) / 2 + offsetY;

                var rect = new PdfSharpCore.Drawing.XRect(posX, posY, widthPt, page4.Height.Point * scale - 140);

                // Para renderização real com HtmlRendererCore.PdfSharpCore, utilize HtmlContainer (ver comentário abaixo).
                // Placeholder: escreve marcador até confirmarmos a lib/versão.
                var marker = "[Pré-visualização HTML aqui - configure HtmlRendererCore para renderização]";
                PdfSharpCore.Drawing.XFont f2;
                try { f2 = new PdfSharpCore.Drawing.XFont("Arial", 12, PdfSharpCore.Drawing.XFontStyle.Bold); }
                catch { f2 = new PdfSharpCore.Drawing.XFont("Helvetica", 12, PdfSharpCore.Drawing.XFontStyle.Bold); }
                gfx4.DrawString(marker, f2, PdfSharpCore.Drawing.XBrushes.DarkGray, new PdfSharpCore.Drawing.XRect(posX, posY, widthPt, 40), PdfSharpCore.Drawing.XStringFormats.TopLeft);
            }

            using var ms = new MemoryStream();
            doc.Save(ms);
            return ms.ToArray();
        }

        private async Task<bool> TryConvertPsWithGhostscriptAsync(string formPsPath, string certTxtPath, string outPdfPath, string ghostscriptPath, CancellationToken ct)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(ghostscriptPath) || !File.Exists(ghostscriptPath))
                {
                    Console.Error.WriteLine($"[Ghostscript] Caminho inválido: '{ghostscriptPath}'");
                    return false;
                }
                // A composição PS + CERT depende do seu .ps. 
                // Se o seu .ps usa 'run' para ler o .cert, você pode precisar gerar um .ps temporário que inclua ambos.
                // Exemplo (ajuste conforme seu template):
                //   - Copiar o form .ps para um novo .ps e no final adicionar: (certTxtPath) (r) file cvx run
                var workPs = Path.Combine(Path.GetDirectoryName(outPdfPath)!, $"form_{Guid.NewGuid():N}.ps");
                File.Copy(formPsPath, workPs, overwrite:true);
                // Concatenar os dados do .cert ao final do .ps (sem linhas em branco extras)
                try
                {
                    var certData = await File.ReadAllTextAsync(certTxtPath, ct);
                    // Sanitiza início do arquivo .cert: remove BOM e linhas iniciais 'BEGIN CERT...'
                    if (!string.IsNullOrEmpty(certData) && certData[0] == '\uFEFF')
                        certData = certData.Substring(1);
                    certData = Regex.Replace(certData, @"^\s*(BEGIN CERT[^\r\n]*\r?\n)+", string.Empty, RegexOptions.IgnoreCase);
                    certData = Regex.Replace(certData, @"^\s+", string.Empty);
                    // Garante que há exatamente uma quebra de linha entre o fim do .ps e o início dos dados (ou nenhuma, se já houver '\n' ao final)
                    bool needsNewline = true;
                    using (var fs = new FileStream(workPs, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        if (fs.Length > 0)
                        {
                            fs.Seek(-1, SeekOrigin.End);
                            int last = fs.ReadByte();
                            needsNewline = last != (int)'\n';
                        }
                    }
                    var toAppend = (needsNewline ? "\n" : string.Empty) + certData; // sem comentários ou linhas em branco
                    await File.AppendAllTextAsync(workPs, toAppend, ct);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[Ghostscript] Falha ao anexar CERT ao PS: {ex.Message}");
                }

                var args = string.IsNullOrWhiteSpace(_gsArgsTemplate)
                    ? $"-dBATCH -dNOPAUSE -sDEVICE=pdfwrite -sOutputFile=\"{outPdfPath}\" \"{workPs}\""
                    : _gsArgsTemplate
                        .Replace("{OUT}", outPdfPath)
                        .Replace("{FORM}", workPs)
                        .Replace("{CERT}", certTxtPath);

                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = ghostscriptPath,
                    Arguments = args,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                var p = System.Diagnostics.Process.Start(psi);
                if (p == null) return false;
                await p.WaitForExitAsync(ct);
                var stdout = await p.StandardOutput.ReadToEndAsync();
                var stderr = await p.StandardError.ReadToEndAsync();
                if (!string.IsNullOrWhiteSpace(stdout)) Console.WriteLine("[Ghostscript][STDOUT] " + stdout);
                if (!string.IsNullOrWhiteSpace(stderr)) Console.Error.WriteLine("[Ghostscript][STDERR] " + stderr);
                var ok = p.ExitCode == 0 && File.Exists(outPdfPath);
                if (!ok)
                {
                    Console.Error.WriteLine($"[Ghostscript] ExitCode={p.ExitCode}. Args={args}");
                }
                return ok;
            }
            catch
            {
                return false;
            }
        }

        private static byte[] TryMergeHtmlIntoPdf(byte[] basePdf, string html)
        {
            try
            {
                using var baseMs = new MemoryStream(basePdf);
                // Abre o PDF base como Import para copiar páginas
                var baseDoc = PdfReader.Open(baseMs, PdfDocumentOpenMode.Import);

                // Gera o PDF do HTML (uma página) via reflexão, se HtmlRendererCore.PdfSharpCore estiver presente
                var genType = Type.GetType("HtmlRendererCore.PdfSharpCore.PdfGenerator, HtmlRendererCore.PdfSharpCore", throwOnError: false);
                var cfgType = Type.GetType("HtmlRendererCore.PdfSharpCore.PdfGenerateConfig, HtmlRendererCore.PdfSharpCore", throwOnError: false);
                var pageSizeType = Type.GetType("HtmlRendererCore.PdfSharpCore.PageSize, HtmlRendererCore.PdfSharpCore", throwOnError: false);
                if (genType == null || cfgType == null || pageSizeType == null)
                {
                    Console.Error.WriteLine("[MergeHtml] HtmlRendererCore.PdfSharpCore não encontrado. HTML será ignorado.");
                    return basePdf;
                }

                object cfg = Activator.CreateInstance(cfgType)!;
                var psProp = cfgType.GetProperty("PageSize");
                if (psProp != null && psProp.CanWrite)
                {
                    var a4 = Enum.Parse(pageSizeType, "A4");
                    psProp.SetValue(cfg, a4);
                }
                // Método: static PdfDocument GeneratePdf(string html, PdfGenerateConfig cfg)
                var method = genType.GetMethod("GeneratePdf", BindingFlags.Public | BindingFlags.Static, new Type[] { typeof(string), cfgType });
                if (method == null)
                {
                    Console.Error.WriteLine("[MergeHtml] Método GeneratePdf não encontrado. HTML será ignorado.");
                    return basePdf;
                }
                var htmlDoc = (PdfDocument)method.Invoke(null, new object[] { html, cfg })!;

                var outDoc = new PdfDocument();
                int count = baseDoc.PageCount;

                // Copia páginas 1..3 (índices 0..2)
                for (int i = 0; i < Math.Min(3, count); i++)
                {
                    outDoc.AddPage(baseDoc.Pages[i]);
                }

                // Adiciona página renderizada do HTML
                if (htmlDoc.PageCount > 0)
                {
                    outDoc.AddPage(htmlDoc.Pages[0]);
                }
                else
                {
                    // Se não conseguiu gerar, apenas retorna o base
                    return basePdf;
                }

                // Copia páginas restantes do base, pulando a antiga página 4 (índice 3)
                for (int i = 4; i < count; i++)
                {
                    outDoc.AddPage(baseDoc.Pages[i]);
                }

                using var outMs = new MemoryStream();
                outDoc.Save(outMs);
                return outMs.ToArray();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[MergeHtml] Falha ao mesclar HTML na página 4: {ex.Message}");
                return basePdf;
            }
        }

        private string ResolvePath(string path, bool expandEnv = false)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            var p = expandEnv ? Environment.ExpandEnvironmentVariables(path) : path;
            if (Path.IsPathRooted(p)) return p;
            // Se começar com wwwroot/, resolva a partir do WebRoot
            var norm = p.Replace('\\', '/');
            if (norm.StartsWith("wwwroot/", StringComparison.OrdinalIgnoreCase))
            {
                var rel = norm.Substring("wwwroot/".Length).Replace('/', Path.DirectorySeparatorChar);
                return Path.Combine(_webRoot, rel);
            }
            return Path.Combine(_contentRoot, p.Replace('/', Path.DirectorySeparatorChar));
        }
    }
}





