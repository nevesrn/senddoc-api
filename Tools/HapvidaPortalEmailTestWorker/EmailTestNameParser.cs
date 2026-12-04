using System.Text.RegularExpressions;

namespace SendDoc.HapvidaPortalEmailTestWorker;

internal static class EmailTestNameParser
{
    private static readonly Regex CoSegment = new(@"\.CO\.(?=\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public sealed record Parsed(
        string NuRemessa,
        string TpEnvio,
        int TpEspecie,
        string BaseName);

    public static bool TryParse(string fileName, out Parsed? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        var stem = Path.GetFileNameWithoutExtension(fileName.Trim());
        if (string.IsNullOrWhiteSpace(stem))
            return false;

        var tpEnvio = DetectTpEnvio(ref stem);
        stem = Regex.Replace(stem, @"\.TXT$", "", RegexOptions.IgnoreCase);
        var tpEspecie = DetectTpEspecie(stem);
        stem = Regex.Replace(stem, @"_COP$", "", RegexOptions.IgnoreCase);

        if (!TryExtractNuRemessa(stem, out var nuRemessa))
            return false;

        parsed = new Parsed(nuRemessa, tpEnvio, tpEspecie, stem);
        return true;
    }

    public static bool IsEmailTestName(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName ?? "");
        return stem.EndsWith("_EMAIL", StringComparison.OrdinalIgnoreCase)
            || stem.EndsWith("_EMAL", StringComparison.OrdinalIgnoreCase)
            || stem.EndsWith("_MAIL", StringComparison.OrdinalIgnoreCase);
    }

    private static string DetectTpEnvio(ref string stem)
    {
        if (stem.EndsWith("_EMAIL", StringComparison.OrdinalIgnoreCase))
        {
            stem = stem[..^6];
            return "E";
        }
        if (stem.EndsWith("_EMAL", StringComparison.OrdinalIgnoreCase))
        {
            stem = stem[..^5];
            return "E";
        }
        if (stem.EndsWith("_MAIL", StringComparison.OrdinalIgnoreCase))
        {
            stem = stem[..^5];
            return "E";
        }
        return "I";
    }

    private static int DetectTpEspecie(string stem)
    {
        if (stem.EndsWith("_COP", StringComparison.OrdinalIgnoreCase)) return 54;
        if (stem.Contains("FECOP", StringComparison.OrdinalIgnoreCase)) return 54;
        if (CoSegment.IsMatch(stem)) return 54;
        if (stem.Split('.').Any(p => p.Equals("CO", StringComparison.OrdinalIgnoreCase))) return 54;
        return 53;
    }

    private static bool TryExtractNuRemessa(string stem, out string nuRemessa)
    {
        nuRemessa = "";
        if (string.IsNullOrWhiteSpace(stem)) return false;

        var nome = Regex.Replace(stem, @"_V\d{2}\.\d{2}$", "", RegexOptions.IgnoreCase);
        nome = Regex.Replace(nome, @"_COP$", "", RegexOptions.IgnoreCase);
        var nums = Regex.Matches(nome, @"\d+").Select(m => m.Value).ToList();
        if (nums.Count == 0) return false;

        nuRemessa = nums.FirstOrDefault(n => n.Length >= 7) ?? nums[0];
        return !string.IsNullOrEmpty(nuRemessa);
    }
}
