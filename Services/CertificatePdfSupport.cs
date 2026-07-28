using System.Diagnostics;

using System.Runtime.InteropServices;

using DinkToPdf;

using DinkToPdf.Contracts;



namespace SendDoc.Api.Services;



internal static class CertificatePdfSupport

{

    private static SemaphoreSlim _dinkGate = new(1, 1);

    private static int _configuredMax = 1;

    private static readonly object NativeLoadLock = new();

    private static readonly object InitLock = new();

    private static bool _dinkNativeLoaded;

    private static string? _dinkNativePath;

    private static IConverter? _sharedConverter;

    private static bool _initialized;



    public static bool IsInitialized => _initialized;



    public static void Initialize(IConfiguration configuration, string contentRoot, string webRoot)

    {

        lock (InitLock)

        {

            var max = ResolveMaxConcurrentHtmlPdf(configuration);

            ConfigureDinkConcurrency(max);



            var nativeDir = ResolveDinkNativeDirectory(configuration, contentRoot, webRoot);

            TryEnsureDinkNativeLoaded(nativeDir);



            _sharedConverter ??= new SynchronizedConverter(new PdfTools());

            _initialized = true;

        }

    }



    public static void ConfigureDinkConcurrency(int max)

    {

        max = Math.Clamp(max, 1, 8);

        if (max == _configuredMax && _dinkGate.CurrentCount > 0)

            return;



        _configuredMax = max;

        var previous = _dinkGate;

        _dinkGate = new SemaphoreSlim(max, max);

        previous.Dispose();

    }



    public static SemaphoreSlim DinkConcurrency => _dinkGate;



    public static string ResolveDinkNativeDirectory(IConfiguration configuration, string contentRoot, string webRoot)

    {

        var configured = configuration.GetSection("CertificadoComunicadoNovo:DinkToPdf:NativePath").Value;

        if (string.IsNullOrWhiteSpace(configured))

            configured = configuration.GetSection("Certificado:DinkToPdf:NativePath").Value;



        var arch = OperatingSystem.IsWindows() ? "win64" : "linux-x64";

        var libName = OperatingSystem.IsWindows() ? "libwkhtmltox.dll" : "libwkhtmltox.so";



        var candidates = new List<string>();

        if (!string.IsNullOrWhiteSpace(configured))

        {

            var norm = configured.Replace('/', Path.DirectorySeparatorChar);

            candidates.Add(Path.IsPathRooted(norm) ? norm : Path.Combine(contentRoot, norm));

        }



        candidates.Add(Path.Combine(webRoot, "tools", "wkhtmltox", arch));

        candidates.Add(Path.Combine(contentRoot, "wwwroot", "tools", "wkhtmltox", arch));



        foreach (var dir in candidates.Distinct(StringComparer.OrdinalIgnoreCase))

        {

            if (File.Exists(Path.Combine(dir, libName)))

                return dir;

        }



        return candidates.FirstOrDefault() ?? Path.Combine(webRoot, "tools", "wkhtmltox", arch);

    }



    public static bool TryEnsureDinkNativeLoaded(string nativeDirectory)

    {

        if (string.IsNullOrWhiteSpace(nativeDirectory) || !Directory.Exists(nativeDirectory))

        {

            Console.Error.WriteLine("[DinkToPdf] Pasta nativa nao configurada.");

            return false;

        }



        lock (NativeLoadLock)

        {

            if (_dinkNativeLoaded && string.Equals(_dinkNativePath, nativeDirectory, StringComparison.OrdinalIgnoreCase))

                return true;



            try

            {

                var libName = OperatingSystem.IsWindows() ? "libwkhtmltox.dll" : "libwkhtmltox.so";

                var dllPath = Path.Combine(nativeDirectory, libName);

                if (!File.Exists(dllPath))

                {

                    Console.Error.WriteLine($"[DinkToPdf] Nativo nao encontrado: {dllPath}");

                    return false;

                }



                NativeLibrary.Load(dllPath);

                _dinkNativeLoaded = true;

                _dinkNativePath = nativeDirectory;

                return true;

            }

            catch (Exception ex)

            {

                Console.Error.WriteLine($"[DinkToPdf] Falha ao carregar nativo: {ex.Message}");

                return false;

            }

        }

    }



    /// <summary>

    /// libwkhtmltox nao e thread-safe: 1 conversao por vez, conversor singleton, sem cancelar Convert() no meio.

    /// Ignora CancellationToken HTTP para nao corromper o motor quando o cliente aborta ou o Azure expira a requisicao.

    /// </summary>

    public static async Task<bool> TryConvertHtmlToPdfAsync(

        HtmlToPdfDocument doc,

        TimeSpan timeout,

        CancellationToken _ = default)

    {

        if (!_initialized || _sharedConverter is null)

        {

            Console.Error.WriteLine("[DinkToPdf] Motor nao inicializado. Chame CertificatePdfSupport.Initialize no startup.");

            return false;

        }



        await _dinkGate.WaitAsync(CancellationToken.None);

        Task? convertTask = null;

        try

        {

            convertTask = Task.Run(() => _sharedConverter.Convert(doc), CancellationToken.None);



            var completed = await Task.WhenAny(convertTask, Task.Delay(timeout)) == convertTask;

            if (!completed)

            {

                Console.Error.WriteLine($"[DinkToPdf] Timeout na conversao ({timeout.TotalSeconds:0}s). Aguardando termino.");

                await convertTask.ConfigureAwait(false);

                return false;

            }



            await convertTask.ConfigureAwait(false);

            return true;

        }

        catch (Exception ex)

        {

            Console.Error.WriteLine($"[DinkToPdf] Erro: {ex.Message}");

            if (convertTask is not null && !convertTask.IsCompleted)

                await DrainConversionTaskAsync(convertTask);

            return false;

        }

        finally

        {

            _dinkGate.Release();

            TryCleanupWkhtmlChildProcesses();

        }

    }



    public static async Task DrainConversionTaskAsync(Task? convertTask)

    {

        if (convertTask is null || convertTask.IsCompleted)

            return;



        try { await convertTask.ConfigureAwait(false); }

        catch { /* conversao abortada ou falhou */ }

    }



    private static void TryCleanupWkhtmlChildProcesses()

    {

        if (!OperatingSystem.IsWindows())

            return;



        foreach (var name in new[] { "wkhtmltopdf", "wkhtmltoimage" })

        {

            try

            {

                foreach (var process in Process.GetProcessesByName(name))

                {

                    using (process)

                    {

                        try

                        {

                            if (!process.HasExited)

                                process.Kill(entireProcessTree: true);

                        }

                        catch { }

                    }

                }

            }

            catch { }

        }

    }



    public static string CreateWorkDirectory(string parentDir)

    {

        var dir = Path.Combine(parentDir, "work", Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(dir);

        return dir;

    }



    public static void TryDeleteWorkDirectory(string? workDir)

    {

        if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir))

            return;



        try { Directory.Delete(workDir, recursive: true); } catch { }

    }



    public static async Task<bool> WaitForProcessOrKillAsync(

        Process process,

        TimeSpan timeout,

        CancellationToken ct,

        string label)

    {

        var waitTask = process.WaitForExitAsync(ct);

        var completed = await Task.WhenAny(waitTask, Task.Delay(timeout, ct)) == waitTask;

        if (!completed || !process.HasExited)

        {

            try

            {

                if (!process.HasExited)

                    process.Kill(entireProcessTree: true);

            }

            catch { }



            Console.Error.WriteLine($"[{label}] Timeout ({timeout.TotalSeconds:0}s). Processo encerrado.");

            return false;

        }



        return true;

    }



    public static int ResolveHtmlPdfTimeoutSeconds(IConfiguration cfg, string sectionPrefix)

    {

        if (int.TryParse(cfg.GetSection($"{sectionPrefix}:HtmlPdfTimeoutSeconds").Value, out var htmlTimeout) && htmlTimeout > 0)

            return htmlTimeout;



        if (int.TryParse(cfg.GetSection($"{sectionPrefix}:TimeoutSeconds").Value, out var sectionTimeout) && sectionTimeout > 0)

            return sectionTimeout;



        if (int.TryParse(cfg.GetSection("Certificado:HtmlPdfTimeoutSeconds").Value, out var certHtmlTimeout) && certHtmlTimeout > 0)

            return certHtmlTimeout;



        if (int.TryParse(cfg.GetSection("Certificado:TimeoutSeconds").Value, out var certTimeout) && certTimeout > 0)

            return certTimeout;



        return 120;

    }



    public static int ResolveMaxConcurrentHtmlPdf(IConfiguration cfg)

    {

        if (int.TryParse(cfg.GetSection("Certificado:MaxConcurrentHtmlPdf").Value, out var max) && max > 0)

            return Math.Clamp(max, 1, 8);



        return 1;

    }



    public static bool ResolveSaveDebugArtifacts(IConfiguration cfg, string sectionPrefix)

    {

        if (bool.TryParse(cfg.GetSection($"{sectionPrefix}:SaveDebugArtifacts").Value, out var sectionValue))

            return sectionValue;



        return bool.TryParse(cfg.GetSection("Certificado:SaveDebugArtifacts").Value, out var certValue) && certValue;

    }

}


