using System.Text;
using System.Text.RegularExpressions;

namespace SendDoc.Api.Services.ProcessAnalysis;

internal static class RecuperaAlterContextBuilder
{
    private static readonly Regex MethodStartRegex = new(
        @"^\s*(?:Public|Private|Friend|Protected)\s+(?:Shared\s+)?(?:Sub|Function)\s+(\w+)\s*\(",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static RecuperaAlterContextDto Build(ProcessAnalysisOptions options, ProcessCatalogEntry entry)
    {
        var recuperaDir = Path.Combine(options.ProgramasRoot, "Recupera", "Recupera");
        var handlerSource = "Catalog";
        var className = entry.ClassName ?? "ClsRecuperaGenerated";
        var methodName = entry.Method ?? "";

        try
        {
            var handler = RecuperaHandlerLookup.Resolve(recuperaDir, entry.Name);
            handlerSource = handler.Source;
            className = handler.ClassName;
            methodName = handler.MethodName;
        }
        catch
        {
            // usa metadados do catalogo
        }

        var sourceFile = ResolveSourceFile(recuperaDir, className);
        var excerpt = ExtractMethodExcerpt(sourceFile, methodName, maxChars: 14_000);

        return new RecuperaAlterContextDto(
            CatalogId: entry.Id,
            ProcessName: entry.Name,
            ClassName: className,
            Method: methodName,
            HandlerSource: handlerSource,
            SourceFile: sourceFile is null ? null : Path.GetFileName(sourceFile),
            Summary: entry.Summary,
            Details: entry.Details,
            PipelineNote: entry.PipelineNote,
            SourceHint: entry.SourceHint,
            MethodSourceExcerpt: excerpt);
    }

    private static string? ResolveSourceFile(string recuperaDir, string className)
    {
        if (string.IsNullOrWhiteSpace(className))
            return null;

        var direct = Path.Combine(recuperaDir, className + ".vb");
        if (File.Exists(direct))
            return direct;

        var match = Directory.GetFiles(recuperaDir, "*.vb", SearchOption.TopDirectoryOnly)
            .FirstOrDefault(f => Path.GetFileNameWithoutExtension(f)
                .Equals(className, StringComparison.OrdinalIgnoreCase));

        return match;
    }

    private static string? ExtractMethodExcerpt(string? filePath, string? methodName, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)
            || string.IsNullOrWhiteSpace(methodName))
        {
            return null;
        }

        string content;
        try { content = File.ReadAllText(filePath, Encoding.UTF8); }
        catch { content = File.ReadAllText(filePath, Encoding.Default); }

        var lines = content.Split('\n');
        var start = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            var m = MethodStartRegex.Match(lines[i]);
            if (m.Success && m.Groups[1].Value.Equals(methodName, StringComparison.OrdinalIgnoreCase))
            {
                start = i;
                break;
            }
        }

        if (start < 0)
            return $"(Metodo {methodName} nao localizado em {Path.GetFileName(filePath)})";

        var depth = 0;
        var sb = new StringBuilder();
        for (var i = start; i < lines.Length; i++)
        {
            var line = lines[i];
            if (MethodStartRegex.IsMatch(line) || Regex.IsMatch(line, @"^\s*(Sub|Function)\s+", RegexOptions.IgnoreCase))
                depth++;

            if (Regex.IsMatch(line, @"^\s*End\s+(Sub|Function)", RegexOptions.IgnoreCase))
            {
                depth--;
                sb.AppendLine(line.TrimEnd('\r'));
                if (depth <= 0)
                    break;
                continue;
            }

            sb.AppendLine(line.TrimEnd('\r'));
            if (sb.Length >= maxChars)
            {
                sb.AppendLine("' ... (codigo truncado no contexto do pedido) ...");
                break;
            }
        }

        return sb.ToString().Trim();
    }
}

internal static class RecuperaHandlerLookup
{
    private static readonly Regex MenuHandlerRegex = new(
        @"ComboBox2\.SelectedItem\s*=\s*""([^""]+)""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex InstanceDeclRegex = new(
        @"Dim\s+(\w+)\s+As\s+New\s+(Cls\w+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex CallRegex = new(
        @"^\s*(\w+)\.(\w+)\s*\(([^)]*)\)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public sealed record HandlerInfo(string Source, string ClassName, string MethodName);

    public static HandlerInfo Resolve(string sourceDir, string processName)
    {
        var normalized = processName.Trim().ToUpperInvariant();
        var form1Path = Path.Combine(sourceDir, "Form1.vb");
        if (File.Exists(form1Path))
        {
            var fromForm = TryFromForm1(form1Path, normalized);
            if (fromForm is not null)
                return fromForm;
        }

        var fromGenerated = TryFromGenerated(sourceDir, normalized);
        if (fromGenerated is not null)
            return fromGenerated;

        throw new InvalidOperationException($"Processo '{processName}' nao encontrado.");
    }

    private static HandlerInfo? TryFromForm1(string form1Path, string normalized)
    {
        var text = File.ReadAllText(form1Path, Encoding.UTF8);
        var instances = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in InstanceDeclRegex.Matches(text))
            instances[m.Groups[1].Value] = m.Groups[2].Value;

        string? pendingMenu = null;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            var menuMatch = MenuHandlerRegex.Match(line);
            if (menuMatch.Success && line.Contains("ComboBox2", StringComparison.OrdinalIgnoreCase))
            {
                pendingMenu = menuMatch.Groups[1].Value;
                continue;
            }

            if (pendingMenu is null
                || !pendingMenu.Trim().ToUpperInvariant().Equals(normalized, StringComparison.Ordinal))
                continue;

            var callMatch = CallRegex.Match(line);
            if (!callMatch.Success)
                continue;

            var varName = callMatch.Groups[1].Value;
            var method = callMatch.Groups[2].Value;
            if (varName.Equals("ClsRecuperaGenerated", StringComparison.OrdinalIgnoreCase))
            {
                return new HandlerInfo("Generated", "ClsRecuperaGenerated", method);
            }

            if (instances.TryGetValue(varName, out var cls))
                return new HandlerInfo("Form1", cls, method);
        }

        return null;
    }

    private static HandlerInfo? TryFromGenerated(string sourceDir, string normalized)
    {
        var manifestPath = Path.Combine(sourceDir, "Generated", "processes.json");
        if (!File.Exists(manifestPath))
            return null;

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        if (!doc.RootElement.TryGetProperty("processes", out var arr))
            return null;

        foreach (var item in arr.EnumerateArray())
        {
            var menuName = item.GetProperty("menuName").GetString();
            if (string.IsNullOrWhiteSpace(menuName)
                || !menuName.Trim().ToUpperInvariant().Equals(normalized, StringComparison.Ordinal))
                continue;

            var method = item.GetProperty("method").GetString();
            if (string.IsNullOrWhiteSpace(method))
                return null;

            return new HandlerInfo("Generated", "ClsRecuperaGenerated", method);
        }

        return null;
    }
}
