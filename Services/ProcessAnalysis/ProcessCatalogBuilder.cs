using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SendDoc.Api.Services.ProcessAnalysis;

internal static class ProcessCatalogBuilder
{
    private static readonly Regex AddRangeRegex = new(
        @"Items\.AddRange\(New Object\(\)\s*\{(?<items>[^}]+)\}\)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex MenuHandlerRegex = new(
        @"ComboBox[12]\.SelectedItem\s*=\s*""([^""]+)""",
        RegexOptions.Compiled);

    private static readonly Regex CallRegex = new(
        @"^\s*(\w+)\.([\w]+)\(",
        RegexOptions.Compiled);

    private static readonly Regex DocTableRowRegex = new(
        @"^\|\s*(.+?)\s*\|\s*`?([^|`]+)`?\s*\|\s*(.+?)\s*\|$",
        RegexOptions.Compiled);

    private static readonly Regex MapaRowRegex = new(
        @"^\|\s*([^|]+?)\s*\|\s*([^|]+?)\s*\|\s*([^|]+?)\s*\|\s*([^|]+?)\s*\|\s*([^|]+?)\s*\|\s*([^|]+?)\s*\|$",
        RegexOptions.Compiled);

    public static IReadOnlyList<ProcessCatalogEntry> Build(ProcessAnalysisOptions options)
        => BuildInternal(options, recuperaOnly: false);

    public static IReadOnlyList<ProcessCatalogEntry> BuildRecuperaOnly(ProcessAnalysisOptions options)
        => BuildInternal(options, recuperaOnly: true);

    private static IReadOnlyList<ProcessCatalogEntry> BuildInternal(ProcessAnalysisOptions options, bool recuperaOnly)
    {
        var docHints = LoadDocHints(options.KnowledgeRoot);
        var entries = new List<ProcessCatalogEntry>();
        var recuperaDir = Path.Combine(options.ProgramasRoot, "Recupera", "Recupera");
        var recuperaPath = Path.Combine(recuperaDir, "Form1.vb");

        if (File.Exists(recuperaPath))
            entries.AddRange(BuildFromDesktopMenu(
                "Recupera",
                recuperaPath,
                recuperaPath,
                "ComboBox2",
                docHints,
                options.KnowledgeRoot,
                "Prepara ou corrige arquivos texto antes do pipeline GLOBAL (pastas ENTRADA/PRODUCAO).",
                recuperaDir));

        if (!recuperaOnly)
        {
            var sisProdPath = Path.Combine(options.ProgramasRoot, "SisProd", "processamento.vb");
            if (File.Exists(sisProdPath))
                entries.AddRange(BuildFromDesktopMenu(
                    "SisProd",
                    sisProdPath,
                    sisProdPath,
                    "ComboBox1",
                    docHints,
                    options.KnowledgeRoot,
                    "Normaliza arquivos texto para producao; saida consumida por processos automaticos.",
                    sourceDirForAnalysis: null));

            entries.AddRange(BuildGlobalServices(options.ProgramasRoot, docHints));
        }

        entries.AddRange(BuildGeneratedRecupera(options.ProgramasRoot, docHints, options.KnowledgeRoot, recuperaDir));

        return entries
            .GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static IEnumerable<ProcessCatalogEntry> BuildFromDesktopMenu(
        string system,
        string formPath,
        string sourceHint,
        string comboName,
        Dictionary<string, DocHint> docHints,
        string knowledgeRoot,
        string defaultPipeline,
        string? sourceDirForAnalysis = null)
    {
        var text = ReadAllText(formPath);
        var menuItems = ExtractAddRangeItems(text, comboName);
        var handlers = ExtractHandlers(text, comboName);
        RecuperaMethodAnalyzer? analyzer = system == "Recupera" && sourceDirForAnalysis != null
            ? new RecuperaMethodAnalyzer(sourceDirForAnalysis)
            : null;

        foreach (var name in menuItems)
        {
            if (string.IsNullOrWhiteSpace(name))
                continue;

            handlers.TryGetValue(NormalizeKey(name), out var handler);
            var doc = FindDocHint(name, docHints);
            var overlay = system == "Recupera"
                ? RecuperaProcessDetailsStore.GetByMethod(knowledgeRoot, handler?.Method)
                  ?? RecuperaProcessDetailsStore.GetByMenuName(knowledgeRoot, name)
                : null;

            var summary = overlay?.Summary
                ?? doc?.Summary
                ?? BuildDefaultSummary(system, name, handler?.ClassName, handler?.Method);

            var details = new List<string>();

            if (analyzer != null
                && !string.IsNullOrWhiteSpace(handler?.ClassName)
                && !string.IsNullOrWhiteSpace(handler?.Method))
            {
                var analysis = analyzer.Analyze(handler.ClassName, handler.Method);
                if (analysis != null)
                {
                    if (overlay?.Summary is null && doc?.Summary is null)
                        summary = analysis.Summary;
                    details.AddRange(analysis.Details);
                }
            }

            if (overlay?.Details.Count > 0)
            {
                details.Add("Complemento operacional (SendDoc-Knowledge):");
                details.AddRange(overlay.Details);
            }

            if (!string.IsNullOrWhiteSpace(handler?.ClassName) && !string.IsNullOrWhiteSpace(handler?.Method))
                details.Insert(0, $"Menu {system} → `{handler.ClassName}.{handler.Method}()`.");

            if (doc?.Details.Count > 0)
            {
                foreach (var d in doc!.Details)
                {
                    if (d.StartsWith("Metodo/documentacao:", StringComparison.OrdinalIgnoreCase)
                        && details.Count > 2)
                        continue;
                    if (!details.Contains(d, StringComparer.OrdinalIgnoreCase))
                        details.Add(d);
                }
            }

            if (details.Count == 0)
                details.Add("Rotina operacional desktop — selecionar arquivos via dialogo e gravar saida em pastas de producao.");

            var pipeline = doc?.PipelineNote ?? defaultPipeline;

            yield return new ProcessCatalogEntry(
                Id: BuildId(system, name),
                System: system,
                Name: name.Trim(),
                Method: handler?.Method,
                ClassName: handler?.ClassName,
                Summary: summary,
                Details: details,
                PipelineNote: pipeline,
                SourceHint: $"{Path.GetFileName(sourceHint)} + codigo VB");
        }
    }

    private static IEnumerable<ProcessCatalogEntry> BuildGlobalServices(string programasRoot, Dictionary<string, DocHint> docHints)
    {
        var mapaPath = Path.Combine(programasRoot, "GLOBAL", "GLOBAL", "SendDoc.Monitoring", "MAPA_OPERACIONAL.md");
        if (!File.Exists(mapaPath))
            yield break;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(mapaPath, Encoding.UTF8))
        {
            if (!line.StartsWith('|') || line.Contains("---") || line.Contains("Servico"))
                continue;

            var parts = line.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 6)
                continue;

            var service = parts[0];
            var display = parts[1];
            var notes = parts[^1];
            if (string.Equals(service, "Servico", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!seen.Add(service))
                continue;

            var name = string.IsNullOrWhiteSpace(display) ? service : display;
            var doc = FindDocHint(name, docHints) ?? FindDocHint(service, docHints);

            var summary = doc?.Summary ?? notes;
            var details = new List<string> { notes };
            if (doc?.Details.Count > 0)
                details.AddRange(doc.Details);
            details.Add($"Servico/processo automatico GLOBAL (`{service}`).");

            yield return new ProcessCatalogEntry(
                Id: BuildId("GLOBAL", service),
                System: "GLOBAL",
                Name: name,
                Method: null,
                ClassName: service,
                Summary: summary,
                Details: details.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                PipelineNote: doc?.PipelineNote ?? "Parte do pipeline de envio/monitoramento SendDoc (ver EMAIL_FLOW.md).",
                SourceHint: "MAPA_OPERACIONAL.md");
        }
    }

    private static IEnumerable<ProcessCatalogEntry> BuildGeneratedRecupera(
        string programasRoot,
        Dictionary<string, DocHint> docHints,
        string knowledgeRoot,
        string recuperaDir)
    {
        var result = new List<ProcessCatalogEntry>();
        var manifestPath = Path.Combine(programasRoot, "Recupera", "Recupera", "Generated", "processes.json");
        if (!File.Exists(manifestPath))
            return result;

        var analyzer = new RecuperaMethodAnalyzer(recuperaDir);

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
            if (!doc.RootElement.TryGetProperty("processes", out var arr))
                return result;

            foreach (var item in arr.EnumerateArray())
            {
                var name = item.GetProperty("menuName").GetString();
                var method = item.GetProperty("method").GetString();
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                var details = new List<string> { "Processo criado via portal Dev (Recupera)." };
                var summary = "Processo gerado via portal Dev (Recupera).";
                var analysis = analyzer.Analyze("ClsRecuperaGenerated", method);
                if (analysis != null)
                {
                    summary = analysis.Summary;
                    details.AddRange(analysis.Details);
                }

                result.Add(new ProcessCatalogEntry(
                    Id: BuildId("Recupera", name + "-generated"),
                    System: "Recupera",
                    Name: name!,
                    Method: method,
                    ClassName: "ClsRecuperaGenerated",
                    Summary: summary,
                    Details: details,
                    PipelineNote: "Processo gerado — layout definido no pedido do portal.",
                    SourceHint: "Generated/processes.json + ClsRecuperaGenerated.vb"));
            }
        }
        catch
        {
            // manifest invalido — ignora entradas geradas
        }

        return result;
    }

    private static List<string> ExtractAddRangeItems(string text, string comboName)
    {
        var marker = $"{comboName}.Items.AddRange";
        var idx = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return new List<string>();

        var slice = text[idx..Math.Min(text.Length, idx + 120_000)];
        var match = AddRangeRegex.Match(slice);
        if (!match.Success)
            return new List<string>();

        return Regex.Matches(match.Groups["items"].Value, "\"([^\"]+)\"")
            .Select(m => m.Groups[1].Value.Replace("\\\"", "\""))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static Dictionary<string, HandlerInfo> ExtractHandlers(string text, string comboName)
    {
        var result = new Dictionary<string, HandlerInfo>(StringComparer.OrdinalIgnoreCase);
        var lines = text.Split('\n');
        string? pendingMenu = null;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var menuMatch = MenuHandlerRegex.Match(line);
            if (menuMatch.Success && line.Contains(comboName, StringComparison.OrdinalIgnoreCase))
            {
                pendingMenu = menuMatch.Groups[1].Value;
                continue;
            }

            if (pendingMenu is null)
                continue;

            var callMatch = CallRegex.Match(line);
            if (!callMatch.Success)
                continue;

            var cls = callMatch.Groups[1].Value;
            var method = callMatch.Groups[2].Value;
            if (cls.Equals("ComboBox1", StringComparison.OrdinalIgnoreCase)
                || cls.Equals("ComboBox2", StringComparison.OrdinalIgnoreCase)
                || cls.Equals("MessageBox", StringComparison.OrdinalIgnoreCase))
                continue;

            result[NormalizeKey(pendingMenu)] = new HandlerInfo(cls, method);
            pendingMenu = null;
        }

        return result;
    }

    private static Dictionary<string, DocHint> LoadDocHints(string knowledgeRoot)
    {
        var hints = new Dictionary<string, DocHint>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in new[] { "RECUPERA.md", "SISPROD.md", "EMAIL_FLOW.md", "GLOBAL_ARCHITECTURE.md" })
        {
            var path = Path.Combine(knowledgeRoot, file);
            if (!File.Exists(path))
                continue;
            ParseDocFile(path, hints);
        }

        AddManualHints(hints);
        return hints;
    }

    private static void ParseDocFile(string path, Dictionary<string, DocHint> hints)
    {
        foreach (var line in File.ReadLines(path, Encoding.UTF8))
        {
            var m = DocTableRowRegex.Match(line);
            if (!m.Success)
                continue;

            var col1 = CleanMd(m.Groups[1].Value);
            var col2 = CleanMd(m.Groups[2].Value);
            var col3 = CleanMd(m.Groups[3].Value);

            if (col1.Contains("Processo", StringComparison.OrdinalIgnoreCase)
                && col2.Contains("Metodo", StringComparison.OrdinalIgnoreCase))
                continue;

            if (col1.Length < 4 || col1.StartsWith("---"))
                continue;

            var key = NormalizeKey(col1);
            hints[key] = new DocHint(
                col3,
                new[] { $"Metodo/documentacao: {col2}. {col3}" },
                null);
        }
    }

    private static void AddManualHints(Dictionary<string, DocHint> hints)
    {
        void Add(string name, string summary, params string[] details)
        {
            hints[NormalizeKey(name)] = new DocHint(summary, details, null);
        }

        Add("HAPVIDA COMUNICADO",
            "Rotinas de comunicados Hapvida (cartas, certificados, e-mail) no Recupera.",
            "Separa, formata ou gera PDF/certificado para comunicados.",
            "Variantes no menu: CARTA INAD, RESCISAO, ATUALIZACAO CADASTRAL, SEPARA ARQUIVO EMAIL, etc.",
            "Saida alimenta fluxo de notificacao/comunicado (Email_Comunicado / SendGrid).");

        Add("HAPVIDA NOTIFICACAO",
            "Rotinas de notificacao Hapvida — separacao, contagem, e-mail.",
            "Prepara arquivos de notificacao antes do envio em massa.",
            "Relacionado a HapvidaNotificacaoConsole e fila Email_Comunicado.");

        Add("ProcessoEntradaHapvida",
            "Monitora ENTRADA_HAPVIDA; separa boletos PJ (automatico) e individual.",
            "Primeira etapa do pipeline de boletos apos preparacao Recupera/SisProd.");

        Add("ProcessoHapvidaJsonEnvio",
            "Gera PDF com senha e JSON SendGrid; coloca na fila por vencimento.",
            "Etapa de PDF/JSON antes do upload e envio SendGrid.");

        Add("SendGridEnvios",
            "Hub unico de disparo SendGrid — le registros Pending no SQL e envia.",
            "Usado para boletos (Email_Envio) e comunicados (Email_Comunicado).");

        Add("HapvidaNotificacaoConsole",
            "Entrada manual de notificacoes: separacao, carimbo Serpro, blob, fila Email_Comunicado.",
            "Operador deposita arquivos na pasta configurada; processo grava pending para SendGridEnvios.");
    }

    private static DocHint? FindDocHint(string name, Dictionary<string, DocHint> hints)
    {
        var key = NormalizeKey(name);
        if (hints.TryGetValue(key, out var exact))
            return exact;

        DocHint? best = null;
        var bestScore = 0;
        foreach (var pair in hints)
        {
            if (key.Contains(pair.Key, StringComparison.OrdinalIgnoreCase)
                || pair.Key.Contains(key, StringComparison.OrdinalIgnoreCase))
            {
                var score = Math.Min(key.Length, pair.Key.Length);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = pair.Value;
                }
            }
        }

        return best;
    }

    private static string BuildDefaultSummary(string system, string name, string? cls, string? method)
    {
        if (!string.IsNullOrWhiteSpace(cls) && !string.IsNullOrWhiteSpace(method))
            return $"Processo {system}: {name} — executa {cls}.{method}().";
        return $"Processo {system}: {name}.";
    }

    private static string BuildId(string system, string name)
    {
        var slug = Regex.Replace(name.ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
        if (string.IsNullOrWhiteSpace(slug))
            slug = "processo";
        return $"{system.ToLowerInvariant()}:{slug}";
    }

    private static string NormalizeKey(string value)
        => Regex.Replace(value.ToUpperInvariant(), @"\s+", " ").Trim();

    private static string CleanMd(string value)
        => value.Trim().Trim('`').Replace("**", "", StringComparison.Ordinal);

    private static string ReadAllText(string path)
    {
        try
        {
            return File.ReadAllText(path, Encoding.UTF8);
        }
        catch
        {
            return File.ReadAllText(path, Encoding.Latin1);
        }
    }

    private sealed record HandlerInfo(string ClassName, string Method);
    private sealed record DocHint(string Summary, IReadOnlyList<string> Details, string? PipelineNote);
}

public sealed class ProcessAnalysisOptions
{
    public string ProgramasRoot { get; set; } = @"C:\ENTRADA\PROGRAMAS";
    public string KnowledgeRoot { get; set; } = @"C:\ENTRADA\PROGRAMAS\SendDoc-Knowledge";
}
