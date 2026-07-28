using System.Text.RegularExpressions;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

/// <summary>
/// Apelido de layout (coluna Tipo): slug unico por template ativo.
/// INADIMPLENCIA / IMOTIVADO / COMUNICADO sao reservados ao import legado.
/// </summary>
public static class ComunicadosEspeciaisTemplateApelido
{
    private static readonly Regex SlugPattern = new(@"^[A-Za-z0-9][A-Za-z0-9_-]*$", RegexOptions.CultureInvariant);

    public static readonly IReadOnlySet<string> LegacyImportTipos = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "INADIMPLENCIA",
        "IMOTIVADO",
        "COMUNICADO"
    };

    public static bool IsLegacyImportTipo(string? apelido) =>
        !string.IsNullOrWhiteSpace(apelido) && LegacyImportTipos.Contains(apelido.Trim());

    public static string? NormalizeApelido(string? raw, bool rejectLegacyForNewTemplate = false)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (trimmed.Length < 2 || trimmed.Length > 64 || !SlugPattern.IsMatch(trimmed))
            return null;

        var normalized = trimmed.ToUpperInvariant();
        if (rejectLegacyForNewTemplate && IsLegacyImportTipo(normalized))
            return null;

        return normalized;
    }

    public static string NormalizeApelidoOrThrow(string raw, bool rejectLegacyForNewTemplate = false)
    {
        if (rejectLegacyForNewTemplate && IsLegacyImportTipo(raw))
        {
            throw new InvalidOperationException(
                "INADIMPLENCIA, IMOTIVADO e COMUNICADO sao reservados ao import legado. Escolha outro apelido.");
        }

        var normalized = NormalizeApelido(raw, rejectLegacyForNewTemplate);
        if (normalized is null)
        {
            throw new InvalidOperationException(
                "Apelido invalido. Use 2 a 64 caracteres (letras, numeros, hifen ou underscore).");
        }

        return normalized;
    }
}
