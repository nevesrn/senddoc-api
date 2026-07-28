using System.Text;

namespace SendDoc.Api.Services.HapvidaBoletos;

internal static class HapvidaResourceParser
{
    public static Dictionary<string, string> ParseFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return new Dictionary<string, string>(StringComparer.Ordinal);

        var enc = HapvidaEncodingHelper.DetectHapvidaInputEncoding(path);
        return ParseLines(File.ReadLines(path, enc));
    }

    public static Dictionary<string, string> ParseBytes(byte[] bytes)
    {
        if (bytes.Length == 0)
            return new Dictionary<string, string>(StringComparer.Ordinal);

        var enc = HapvidaEncodingHelper.DetectHapvidaInputEncoding(bytes);
        var text = enc.GetString(bytes);
        return ParseLines(text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None));
    }

    public static Dictionary<string, string> ParseLines(IEnumerable<string> lines)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var rawLine in lines)
        {
            if (string.IsNullOrWhiteSpace(rawLine)) continue;

            var parts = rawLine.Split('#');
            if (parts.Length < 2) continue;

            map[parts[0]] = parts[1];
        }

        return map;
    }
}
