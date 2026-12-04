using System.Text.RegularExpressions;

namespace SendDoc.Api.Services.HapvidaBoletos;

/// <summary>
/// Interpreta nomes de PDF de teste (ex.: H.FI.BI.6205449_POLO_2_127831_EMAIL.PDF).
/// </summary>
public static class HapvidaPdfTestFileParser
{
    private static readonly Regex VersionImpSuffix = new(@"_V\d+_IMP$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex CoSegment = new(@"\.CO\.(?=\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public sealed record ParsedPdfTest(
        string NuRemessa,
        string TpEnvio,
        int TpEspecie,
        string BaseName);

    public static bool TryParse(string fileName, out ParsedPdfTest? parsed, out string? error)
    {
        parsed = null;
        error = null;

        if (string.IsNullOrWhiteSpace(fileName))
        {
            error = "Nome de arquivo vazio.";
            return false;
        }

        var name = Path.GetFileName(fileName).Trim();
        if (!name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            error = "Arquivo deve ser .PDF.";
            return false;
        }

        var stem = Path.GetFileNameWithoutExtension(name);
        stem = NormalizeStem(stem);

        var tpEnvio = DetectTpEnvio(ref stem);
        var tpEspecie = DetectTpEspecie(stem);
        stem = StripCopSuffix(stem);

        if (!TryExtractNuRemessa(stem, out var nuRemessa))
        {
            error = "Nao foi possivel extrair o numero da remessa do nome.";
            return false;
        }

        parsed = new ParsedPdfTest(nuRemessa, tpEnvio, tpEspecie, stem);
        return true;
    }

    private static string NormalizeStem(string stem)
    {
        stem = VersionImpSuffix.Replace(stem, "");
        if (stem.EndsWith("_IMP", StringComparison.OrdinalIgnoreCase))
            stem = stem[..^4];
        if (stem.EndsWith("_PRINT", StringComparison.OrdinalIgnoreCase))
            stem = stem[..^6];
        return stem;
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
        if (IsCopStem(stem)) return 54;
        return 53;
    }

    private static string StripCopSuffix(string stem)
    {
        stem = Regex.Replace(stem, @"_COP$", "", RegexOptions.IgnoreCase);
        return stem;
    }

    private static bool IsCopStem(string stem)
    {
        if (stem.EndsWith("_COP", StringComparison.OrdinalIgnoreCase)) return true;
        if (stem.Contains("FECOP", StringComparison.OrdinalIgnoreCase)) return true;
        if (CoSegment.IsMatch(stem)) return true;
        return stem.Split('.').Any(p => p.Equals("CO", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Alinhado ao monitor (HapvidaFileHelpers.TryExtrairRemessaENumArquivo).</summary>
    private static bool TryExtractNuRemessa(string stem, out string nuRemessa)
    {
        nuRemessa = "";
        if (string.IsNullOrWhiteSpace(stem)) return false;

        var nome = Regex.Replace(stem, @"_V\d{2}\.\d{2}$", "", RegexOptions.IgnoreCase);
        nome = Regex.Replace(nome, @"_COP$", "", RegexOptions.IgnoreCase);
        var nums = Regex.Matches(nome, @"\d+").Select(m => m.Value).ToList();
        if (nums.Count == 0) return false;

        // H.FECOP.BE.6197589_POLO_2_.127766 → 6197589 (nao o 127766, que e o num arquivo)
        nuRemessa = nums.FirstOrDefault(n => n.Length >= 7) ?? nums[0];
        return !string.IsNullOrEmpty(nuRemessa);
    }
}
