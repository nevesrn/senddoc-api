namespace SendDoc.HapvidaPortalEmailTestWorker;

internal sealed class ProcessadoPathResolver
{
    private readonly string[] _downloadsRoots;
    private readonly IReadOnlyList<(string From, string To)> _maps;

    public ProcessadoPathResolver(IConfiguration cfg)
    {
        _downloadsRoots = cfg.GetSection("PortalEmailTest:DownloadsIndividualRoots").Get<string[]>()
            ?? Array.Empty<string>();
        _maps = (cfg.GetSection("PortalEmailTest:PathMaps").Get<List<PathMap>>() ?? new())
            .Where(m => !string.IsNullOrWhiteSpace(m.From) && !string.IsNullOrWhiteSpace(m.To))
            .Select(m => (m.From!, m.To!))
            .ToList();
    }

    public IReadOnlyDictionary<(string NuRemessa, int TpEspecie), string> IndexEmailFiles()
    {
        var map = new Dictionary<(string, int), string>();
        foreach (var root in _downloadsRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                continue;

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(root, "*_EMAIL.TXT", SearchOption.AllDirectories);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                if (file.IndexOf("PROCESSADO", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                if (!EmailTestNameParser.TryParse(file, out var parsed) || parsed is null || parsed.TpEnvio != "E")
                    continue;
                map.TryAdd((parsed.NuRemessa, parsed.TpEspecie), file);
            }
        }
        return map;
    }

    public string? ResolveProcessadoDir(string? caminhoSaida)
    {
        if (string.IsNullOrWhiteSpace(caminhoSaida))
            return null;

        foreach (var candidate in EnumerateCandidates(caminhoSaida.Trim()))
        {
            if (File.Exists(candidate))
                return Path.GetDirectoryName(candidate);
            if (Directory.Exists(candidate))
                return EndsWithProcessado(candidate) ? candidate : FindProcessadoParent(candidate);
            var dir = Path.GetDirectoryName(candidate);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) && EndsWithProcessado(dir))
                return dir;
        }

        return null;
    }

    private IEnumerable<string> EnumerateCandidates(string caminho)
    {
        yield return caminho;

        foreach (var (from, to) in _maps)
        {
            if (caminho.StartsWith(from, StringComparison.OrdinalIgnoreCase))
                yield return to + caminho[from.Length..];
        }

        var suffix = ExtractIndividualSuffix(caminho);
        if (string.IsNullOrWhiteSpace(suffix))
            yield break;

        foreach (var root in _downloadsRoots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            yield return Path.Combine(root.TrimEnd('\\', '/'), suffix);
        }
    }

    internal static string? ExtractIndividualSuffix(string caminho)
    {
        var norm = caminho.Replace('/', '\\');
        var match = System.Text.RegularExpressions.Regex.Match(
            norm,
            @"\\(\d{8}\\VENC[^\\]+\\[^\\]+\\PROCESSADO)(?:\\|$)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (match.Success)
            return match.Groups[1].Value;

        match = System.Text.RegularExpressions.Regex.Match(
            norm,
            @"\\(\d{8}\\BOLETO ESPECIAL(?:\\[^\\]+)?\\PROCESSADO)(?:\\|$)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (match.Success)
            return match.Groups[1].Value;

        match = System.Text.RegularExpressions.Regex.Match(
            norm,
            @"\\(\d{8}\\VENC[^\\]+\\[^\\]+\\PROCESSADO\\[^\\]+)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? Path.GetDirectoryName(match.Groups[1].Value) : null;
    }

    private static bool EndsWithProcessado(string path) =>
        path.TrimEnd('\\', '/').EndsWith("PROCESSADO", StringComparison.OrdinalIgnoreCase);

    private static string? FindProcessadoParent(string path)
    {
        var current = path;
        while (!string.IsNullOrWhiteSpace(current))
        {
            if (EndsWithProcessado(current))
                return current;
            current = Path.GetDirectoryName(current);
        }
        return null;
    }

    private sealed class PathMap
    {
        public string? From { get; set; }
        public string? To { get; set; }
    }
}
