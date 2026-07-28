using System.Text.Json;

namespace SendDoc.Api.Services.ProcessAnalysis;

internal static class RecuperaProcessDetailsStore
{
    private static readonly object Lock = new();
    private static Dictionary<string, ProcessDetailOverlay>? _cache;

    public static ProcessDetailOverlay? GetByMethod(string knowledgeRoot, string? methodName)
    {
        if (string.IsNullOrWhiteSpace(methodName))
            return null;

        var map = Load(knowledgeRoot);
        map.TryGetValue(Normalize(methodName), out var overlay);
        return overlay;
    }

    public static ProcessDetailOverlay? GetByMenuName(string knowledgeRoot, string menuName)
    {
        var map = Load(knowledgeRoot);
        foreach (var pair in map)
        {
            if (pair.Value.MenuNames.Any(m => Normalize(m) == Normalize(menuName)))
                return pair.Value;
        }

        return null;
    }

    private static Dictionary<string, ProcessDetailOverlay> Load(string knowledgeRoot)
    {
        lock (Lock)
        {
            if (_cache != null)
                return _cache;

            _cache = new Dictionary<string, ProcessDetailOverlay>(StringComparer.OrdinalIgnoreCase);
            var path = Path.Combine(knowledgeRoot, "recupera", "process-details.json");
            if (!File.Exists(path))
                return _cache;

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                foreach (var item in doc.RootElement.EnumerateObject())
                {
                    var summary = item.Value.TryGetProperty("summary", out var s) ? s.GetString() : null;
                    var details = item.Value.TryGetProperty("details", out var d)
                        ? d.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList()
                        : [];
                    var menus = item.Value.TryGetProperty("menuNames", out var m)
                        ? m.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList()
                        : [];

                    _cache[item.Name] = new ProcessDetailOverlay(summary, details, menus);
                }
            }
            catch
            {
                // json invalido — ignora overlay manual
            }

            return _cache;
        }
    }

    private static string Normalize(string value)
        => value.Trim().TrimEnd('(', ')').ToUpperInvariant();
}

internal sealed record ProcessDetailOverlay(
    string? Summary,
    IReadOnlyList<string> Details,
    IReadOnlyList<string> MenuNames);
