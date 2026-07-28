using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SendDoc.Api.Services.HapvidaBoletos;
using System.Text;

namespace RunHapvidaPortalEntrada;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        if (args.Length < 1 || args.Contains("-h") || args.Contains("--help"))
        {
            PrintUsage();
            return args.Length < 1 ? 1 : 0;
        }

        var step = GetArgValue(args, "--step")?.ToLowerInvariant() ?? "all";
        var generatePdf = args.Contains("--pdf") || step == "pdf" || step == "all";
        var target = Path.GetFullPath(args.First(a => !a.StartsWith('-')));
        var raiz = GetArgValue(args, "--raiz") ?? @"C:\ENTRADA\ENVIOS_HAPVIDA";
        var resourcePath = GetArgValue(args, "--resource") ?? @"C:\ENTRADA\RESOURCES\resource\hapvida_resource.txt";
        var gsPath = GetArgValue(args, "--gs");

        if (!File.Exists(target) && !Directory.Exists(target))
        {
            Console.Error.WriteLine($"Nao encontrado: {target}");
            return 1;
        }

        var options = Options.Create(new HapvidaBoletosOptions { ResourceFilePath = resourcePath });
        var resources = new HapvidaResourceMessageProvider(options, NullLogger<HapvidaResourceMessageProvider>.Instance);
        var preprocessor = new HapvidaBoletoEntradaPreprocessor(resources);
        var montaBuilder = new HapvidaBoletoMontaBuilder();

        var jobs = ResolveJobs(target, step);
        if (jobs.Count == 0)
        {
            Console.Error.WriteLine("Nenhum arquivo compativel com a etapa solicitada.");
            return 1;
        }

        var ok = 0;
        var fail = 0;

        foreach (var job in jobs)
        {
            try
            {
                await RunJobAsync(job, step, generatePdf, preprocessor, montaBuilder, raiz, gsPath);
                Console.WriteLine($"[OK] {job.Label}");
                ok++;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[ERRO] {job.Label}: {ex.Message}");
                fail++;
            }
        }

        Console.WriteLine($"Concluido: {ok} ok, {fail} erro(s).");
        return fail > 0 ? 2 : 0;
    }

    private static async Task RunJobAsync(
        PipelineJob job,
        string step,
        bool generatePdf,
        IHapvidaBoletoEntradaPreprocessor preprocessor,
        IHapvidaBoletoMontaBuilder montaBuilder,
        string raiz,
        string? gsPath)
    {
        var runEntrada = step is "all" or "entrada";
        var runMonta = step is "all" or "processado" or "monta";
        var runPdf = generatePdf && step is "all" or "pdf" or "processado" or "monta";

        if (runEntrada || runMonta || runPdf)
            CleanPipelineOutputs(job, step);

        if (runEntrada)
        {
            if (string.IsNullOrEmpty(job.RawPath))
                throw new InvalidOperationException("Etapa entrada requer arquivo .TXT bruto.");

            await HapvidaBoletoPipeline.RunEntradaAsync(
                preprocessor,
                job.RawPath,
                job.EntradaPath,
                job.OriginalTxtName,
                empresaOverride: null,
                CancellationToken.None);

            Console.WriteLine($"  [1] {Path.GetFileName(job.RawPath)} -> {Path.GetFileName(job.EntradaPath)}");
        }

        if (runMonta)
        {
            if (!File.Exists(job.EntradaPath))
                throw new FileNotFoundException($"Arquivo _entrada nao encontrado: {Path.GetFileName(job.EntradaPath)}");

            await HapvidaBoletoPipeline.RunMontaFromEntradaAsync(
                montaBuilder,
                job.EntradaPath,
                job.ProcessadoPath,
                job.OriginalTxtName,
                CancellationToken.None);

            Console.WriteLine($"  [2] {Path.GetFileName(job.EntradaPath)} -> {Path.GetFileName(job.ProcessadoPath)}");
        }

        if (runPdf)
        {
            if (!File.Exists(job.ProcessadoPath))
                throw new FileNotFoundException($"Arquivo _processado nao encontrado: {Path.GetFileName(job.ProcessadoPath)}");

            var psTemplate = HapvidaPortalPipeline.ResolvePsTemplate(raiz, job.OriginalTxtName);
            await HapvidaPortalGhostscript.ConvertAsync(psTemplate, job.ProcessadoPath, job.PdfPath, gsPath, CancellationToken.None);
            Console.WriteLine($"  [3] {Path.GetFileName(job.ProcessadoPath)} -> {Path.GetFileName(job.PdfPath)}");
        }
    }

    private static List<PipelineJob> ResolveJobs(string target, string step)
    {
        var jobs = new List<PipelineJob>();

        if (File.Exists(target))
        {
            var job = JobFromPath(target, step);
            if (job is not null) jobs.Add(job);
            return jobs;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var jobsByBase = new Dictionary<string, PipelineJob>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(target, "*.*", SearchOption.TopDirectoryOnly))
        {
            if (!file.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) continue;
            if (!seen.Add(file)) continue;

            var name = Path.GetFileName(file);
            if (step is not "pdf")
            {
                if (name.Contains("_entrada", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.Contains("_processado", StringComparison.OrdinalIgnoreCase)) continue;
            }

            var job = JobFromPath(file, step);
            if (job is null) continue;

            // Um job por lote (.TXT bruto); evita remontar o mesmo lote via _entrada.txt na pasta.
            jobsByBase[job.OriginalTxtName] = job;
        }

        return jobsByBase.Values.OrderBy(j => j.Label, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void CleanPipelineOutputs(PipelineJob job, string step)
    {
        try
        {
            if (step is "all" or "entrada" && File.Exists(job.EntradaPath))
                File.Delete(job.EntradaPath);
            if (step is "all" or "processado" or "monta" && File.Exists(job.ProcessadoPath))
                File.Delete(job.ProcessadoPath);
            if (step is "all" or "pdf" or "processado" or "monta" && File.Exists(job.PdfPath))
                File.Delete(job.PdfPath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  [AVISO] Nao foi possivel limpar saidas anteriores: {ex.Message}");
        }
    }

    private static PipelineJob? JobFromPath(string path, string step)
    {
        var dir = Path.GetDirectoryName(path)!;
        string baseName;
        string? rawPath = null;
        string entradaPath;
        string originalTxtName;

        if (HapvidaPortalPipeline.IsEntradaFile(path))
        {
            if (step is "all" or "entrada") return null;
            baseName = HapvidaPortalPipeline.BaseFromEntrada(path);
            entradaPath = path;
            originalTxtName = HapvidaPortalPipeline.OriginalTxtName(baseName);
            rawPath = Path.Combine(dir, originalTxtName);
            if (!File.Exists(rawPath)) rawPath = null;
        }
        else if (path.Contains("_processado", StringComparison.OrdinalIgnoreCase))
        {
            if (step is not "pdf") return null;
            baseName = Path.GetFileNameWithoutExtension(path);
            if (baseName.EndsWith("_processado", StringComparison.OrdinalIgnoreCase))
                baseName = baseName[..^"_processado".Length];
            entradaPath = Path.Combine(dir, HapvidaBoletoPipeline.EntradaFileName(baseName));
            originalTxtName = HapvidaPortalPipeline.OriginalTxtName(baseName);
        }
        else if (HapvidaPortalPipeline.IsRawSourceFile(path))
        {
            baseName = HapvidaPortalPipeline.BaseFromRaw(path);
            rawPath = path;
            entradaPath = Path.Combine(dir, HapvidaBoletoPipeline.EntradaFileName(baseName));
            originalTxtName = Path.GetFileName(path).ToUpperInvariant();
        }
        else
        {
            return null;
        }

        if (step is "entrada" && rawPath is null) return null;
        if (step is "processado" or "monta" && !File.Exists(entradaPath) && rawPath is null) return null;

        return new PipelineJob(
            Label: originalTxtName,
            RawPath: rawPath,
            EntradaPath: entradaPath,
            ProcessadoPath: Path.Combine(dir, HapvidaBoletoPipeline.ProcessadoFileName(baseName)),
            PdfPath: Path.Combine(dir, baseName + ".pdf"),
            OriginalTxtName: originalTxtName);
    }

    private static string? GetArgValue(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                return args[i][(name.Length + 1)..].Trim().Trim('"');

            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return args[i + 1].Trim().Trim('"');
        }

        return null;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            Uso: RunHapvidaPortalEntrada <pasta-ou-arquivo> [opcoes]

            Cadeia obrigatoria:
              C.FI.BI.CO.5832760.TXT
                -> C.FI.BI.CO.5832760_entrada.txt      (EntradaHapvida)
                -> C.FI.BI.CO.5832760_processado.txt   (JsonEnvio monta, le SOMENTE _entrada.txt)
                -> C.FI.BI.CO.5832760.pdf               (opcional)

            --step all         Todas as etapas a partir do .TXT bruto (padrao)
            --step entrada     So gera _entrada.txt
            --step processado  So gera _processado.txt a partir de _entrada.txt existente
            --step pdf         So gera PDF a partir de _processado.txt existente
            --pdf              Inclui PDF quando --step all ou processado

            --raiz, --resource, --gs  (ver versao anterior)
            """);
    }

    private sealed record PipelineJob(
        string Label,
        string? RawPath,
        string EntradaPath,
        string ProcessadoPath,
        string PdfPath,
        string OriginalTxtName);
}
