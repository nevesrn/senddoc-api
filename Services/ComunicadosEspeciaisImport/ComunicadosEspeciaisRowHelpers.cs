using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using SendDoc.Api.Services.ComunicadosEspeciaisSequence;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

internal static class ComunicadosEspeciaisRowHelpers
{
    public static string SheetValue(SheetRow row, int fallbackIndex, params string[] names)
    {
        foreach (var name in names)
        {
            var key = ComunicadosEspeciaisXlsxReader.NormalizeHeader(name);
            if (row.ValuesByHeader.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }

        return fallbackIndex >= 0 && fallbackIndex < row.Values.Count ? row.Values[fallbackIndex].Trim() : "";
    }

    public static string Emails(SheetRow row) =>
        string.Join(",", OrderedImportEmails(row));

    public static IReadOnlyList<string> OrderedImportEmails(SheetRow row)
    {
        var result = new List<string>();
        foreach (var header in new[] { "EMAIL1", "EMAIL2", "EMAIL3" })
        {
            foreach (var email in SplitEmails(SheetValue(row, -1, header)))
                AddEmailDistinct(result, email);
        }

        if (result.Count > 0)
            return result;

        var legacyParts = new[]
        {
            SheetValue(row, -1, "EMAIL"),
            SheetValue(row, -1, "EMAILUSUARIOTITULAR"),
            SheetValue(row, -1, "TENTATIVA1"),
            SheetValue(row, -1, "TENTATIVA2"),
            SheetValue(row, -1, "TENTATIVA3"),
            SheetValue(row, 5)
        };

        foreach (var email in legacyParts.SelectMany(SplitEmails))
            AddEmailDistinct(result, email);

        return result;
    }

    public static string FirstEmail(SheetRow row) => OrderedImportEmails(row).FirstOrDefault() ?? "";

    public static bool HasAnyContact(SheetRow row) =>
        HasAnyContact(row, emailOnly: false);

    public static bool HasAnyContact(SheetRow row, bool emailOnly)
    {
        if (emailOnly)
            return OrderedImportEmails(row).Count > 0;

        return HasAnyContact(
            FirstEmail(row),
            ExtractContactInfo(row).Email2,
            ExtractContactInfo(row).Email3,
            ExtractContactInfo(row).Whatsapp1,
            ExtractContactInfo(row).Whatsapp2);
    }

    private static bool HasAnyContact(
        string? email1,
        string? email2,
        string? email3,
        string? whatsapp1,
        string? whatsapp2) =>
        ComunicadoEspecialContactSequence.HasAnyContact(email1, email2, email3, whatsapp1, whatsapp2);

    public static string PrimaryContactKey(SheetRow row)
    {
        var contact = ExtractContactInfo(row);
        var email1 = FirstEmail(row);
        var firstStep = ComunicadoEspecialContactSequence.GetFirstStep(
            email1,
            contact.Email2,
            contact.Email3,
            contact.Whatsapp1,
            contact.Whatsapp2);
        if (firstStep is null)
            return "";

        var value = ComunicadoEspecialContactSequence.GetValueAtStep(
            firstStep.Value,
            email1,
            contact.Email2,
            contact.Email3,
            contact.Whatsapp1,
            contact.Whatsapp2);
        return string.IsNullOrWhiteSpace(value) ? "" : NormalizeKey(value);
    }

    public static ComunicadosEspeciaisContactInfo ExtractContactInfo(SheetRow row, bool emailOnly = false)
    {
        var emails = OrderedImportEmails(row);
        var info = new ComunicadosEspeciaisContactInfo(
            emails.Count > 1 ? Trunc(emails[1], 320) : null,
            emails.Count > 2 ? Trunc(emails[2], 320) : null,
            Trunc(OnlyDigits(SheetValue(row, -1, "WHATSAPP1")), 20),
            Trunc(OnlyDigits(SheetValue(row, -1, "WHATSAPP2")), 20),
            Trunc(SheetValue(row, -1, "LOGRADOURO"), 200),
            Trunc(SheetValue(row, -1, "NUMERO"), 20),
            Trunc(SheetValue(row, -1, "BAIRRO"), 100),
            Trunc(SheetValue(row, -1, "CIDADE"), 100),
            Trunc(SheetValue(row, -1, "UF"), 2),
            Trunc(OnlyDigits(SheetValue(row, -1, "CEP")), 10));

        return emailOnly ? info.WithoutWhatsApp() : info;
    }

    private static void AddEmailDistinct(List<string> target, string email)
    {
        if (target.Any(x => string.Equals(x, email, StringComparison.OrdinalIgnoreCase)))
            return;
        target.Add(email);
    }

    public static IEnumerable<string> SplitEmails(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            yield break;

        foreach (var item in value.Split(new[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (item.Contains('@') && item.Contains('.'))
                yield return item;
        }
    }

    public static DateTime? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();

        if (DateTime.TryParse(trimmed, new CultureInfo("pt-BR"), DateTimeStyles.None, out var parsed))
            return parsed;

        foreach (var format in new[] { "dd/MM/yyyy", "d/M/yyyy", "yyyy-MM-dd", "dd-MM-yyyy" })
        {
            if (DateTime.TryParseExact(trimmed, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
                return parsed;
        }

        // Serial Excel/OLE — apenas faixa legal; CNPJ/CPF numéricos ficam fora e não disparam exceção.
        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial)
            && serial >= 1
            && serial <= 2958465.99999999)
        {
            try
            {
                return DateTime.FromOADate(serial);
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        return null;
    }

    public static string FormatDateText(string? value)
    {
        var parsed = ParseDate(value);
        return parsed.HasValue ? parsed.Value.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) : (value ?? "").Trim();
    }

    public static string NormalizeKey(string value) => ComunicadosEspeciaisXlsxReader.NormalizeHeader(value);

    public static string OnlyDigits(string? value) => Regex.Replace(value ?? "", @"\D", "");

    public static string Trunc(string? value, int length) =>
        string.IsNullOrEmpty(value) ? "" : (value.Length <= length ? value : value[..length]);

    /// <summary>Operadora da planilha (coluna OPERADORA); fallback para NdiSp quando vazio.</summary>
    public static string ResolveOperadora(SheetRow? row, ComunicadosEspeciaisNdiSpOptions ndi)
    {
        if (row is null)
            return ndi.NomeOperadora;

        var operadora = SheetValue(row, 0, "OPERADORA", "NOMEOPERADORA");
        return string.IsNullOrWhiteSpace(operadora) ? ndi.NomeOperadora : operadora.Trim();
    }

    public static string Html(string? value) => WebUtility.HtmlEncode(value ?? "");
}
