using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

internal static class ComunicadosEspeciaisXlsxReader
{
    public static IReadOnlyList<SheetRow> ReadSheet(byte[] bytes, string preferredType)
    {
        using var mem = new MemoryStream(bytes, writable: false);
        using var archive = new ZipArchive(mem, ZipArchiveMode.Read, leaveOpen: false);
        return ReadSheet(archive, preferredType);
    }

    private static IReadOnlyList<SheetRow> ReadSheet(ZipArchive archive, string preferredType)
    {
        var sharedStrings = ReadSharedStrings(archive);
        var sheetEntry = ResolveWorksheetEntry(archive, preferredType)
            ?? throw new InvalidOperationException("Planilha XLSX sem worksheet.");

        using var stream = sheetEntry.Open();
        var doc = XDocument.Load(stream);
        var rawRows = new List<(int RowNumber, List<string> Values)>();

        foreach (var row in doc.Descendants().Where(e => e.Name.LocalName == "row"))
        {
            var rowNumber = int.TryParse(row.Attribute("r")?.Value, out var rn) ? rn : rawRows.Count + 1;
            var values = new List<string>();

            foreach (var cell in row.Elements().Where(e => e.Name.LocalName == "c"))
            {
                var index = CellIndex(cell.Attribute("r")?.Value);
                while (values.Count <= index)
                    values.Add("");

                values[index] = CellText(cell, sharedStrings);
            }

            if (values.Any(v => !string.IsNullOrWhiteSpace(v)))
                rawRows.Add((rowNumber, values));
        }

        if (rawRows.Count == 0)
            return Array.Empty<SheetRow>();

        var headers = rawRows[0].Values.Select(NormalizeHeader).ToList();
        var result = new List<SheetRow>();

        foreach (var raw in rawRows.Skip(1))
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < raw.Values.Count; i++)
            {
                if (i < headers.Count && !string.IsNullOrWhiteSpace(headers[i]) && !dict.ContainsKey(headers[i]))
                    dict[headers[i]] = raw.Values[i];
            }

            result.Add(new SheetRow(raw.RowNumber, raw.Values, dict));
        }

        return result;
    }

    public static IReadOnlyList<string> ReadHeaderKeys(byte[] bytes, string preferredType)
    {
        using var mem = new MemoryStream(bytes, writable: false);
        using var archive = new ZipArchive(mem, ZipArchiveMode.Read, leaveOpen: false);
        var sharedStrings = ReadSharedStrings(archive);
        var sheetEntry = ResolveWorksheetEntry(archive, preferredType)
            ?? throw new InvalidOperationException("Planilha XLSX sem worksheet.");

        using var stream = sheetEntry.Open();
        var doc = XDocument.Load(stream);
        foreach (var row in doc.Descendants().Where(e => e.Name.LocalName == "row"))
        {
            var values = new List<string>();
            foreach (var cell in row.Elements().Where(e => e.Name.LocalName == "c"))
            {
                var index = CellIndex(cell.Attribute("r")?.Value);
                while (values.Count <= index)
                    values.Add("");
                values[index] = CellText(cell, sharedStrings);
            }

            if (values.Any(v => !string.IsNullOrWhiteSpace(v)))
                return values.Select(NormalizeHeader).Where(h => !string.IsNullOrWhiteSpace(h)).ToList();
        }

        return Array.Empty<string>();
    }

    private static ZipArchiveEntry? ResolveWorksheetEntry(ZipArchive archive, string preferredType)
    {
        var sheets = ReadWorkbookSheets(archive);
        var preferred = sheets.FirstOrDefault(s => MatchesPreferredType(s.Name, preferredType) && !s.Hidden)
            ?? sheets.FirstOrDefault(s => MatchesPreferredType(s.Name, preferredType))
            ?? sheets.FirstOrDefault(s => !s.Hidden)
            ?? sheets.FirstOrDefault();

        if (preferred != null)
            return archive.GetEntry(preferred.Path);

        return archive.GetEntry("xl/worksheets/sheet1.xml")
            ?? archive.Entries.FirstOrDefault(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
    }

    private static List<WorkbookSheet> ReadWorkbookSheets(ZipArchive archive)
    {
        var workbookEntry = archive.GetEntry("xl/workbook.xml");
        var relsEntry = archive.GetEntry("xl/_rels/workbook.xml.rels");
        if (workbookEntry == null || relsEntry == null)
            return new List<WorkbookSheet>();

        using var workbookStream = workbookEntry.Open();
        using var relsStream = relsEntry.Open();
        var workbook = XDocument.Load(workbookStream);
        var rels = XDocument.Load(relsStream);

        var targets = rels.Descendants()
            .Where(e => e.Name.LocalName == "Relationship")
            .Select(e => new
            {
                Id = e.Attribute("Id")?.Value ?? "",
                Target = e.Attribute("Target")?.Value ?? ""
            })
            .Where(x => !string.IsNullOrWhiteSpace(x.Id) && x.Target.Contains("worksheets/", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(x => x.Id, x => "xl/" + x.Target.Replace("\\", "/", StringComparison.Ordinal).TrimStart('/'), StringComparer.OrdinalIgnoreCase);

        XNamespace relNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        var result = new List<WorkbookSheet>();
        foreach (var sheet in workbook.Descendants().Where(e => e.Name.LocalName == "sheet"))
        {
            var relId = sheet.Attribute(relNs + "id")?.Value ?? "";
            if (!targets.TryGetValue(relId, out var path))
                continue;

            result.Add(new WorkbookSheet(
                sheet.Attribute("name")?.Value ?? "",
                path,
                string.Equals(sheet.Attribute("state")?.Value, "hidden", StringComparison.OrdinalIgnoreCase)));
        }

        return result;
    }

    private static bool MatchesPreferredType(string sheetName, string preferredType)
    {
        var name = NormalizeHeader(sheetName);
        return preferredType switch
        {
            "INADIMPLENCIA" => name.Contains("INADIMPLENCIA", StringComparison.Ordinal),
            "IMOTIVADO" => name.Contains("RESCISAO", StringComparison.Ordinal) || name.Contains("IMOTIV", StringComparison.Ordinal),
            "COMUNICADO" => name.Contains("COMUNICADO", StringComparison.Ordinal) || name.Contains("ATUALIZACAO", StringComparison.Ordinal),
            _ => false
        };
    }

    private static List<string> ReadSharedStrings(ZipArchive archive)
    {
        var entry = archive.GetEntry("xl/sharedStrings.xml");
        if (entry == null)
            return new List<string>();

        using var stream = entry.Open();
        var doc = XDocument.Load(stream);
        return doc.Descendants().Where(e => e.Name.LocalName == "si")
            .Select(si => string.Concat(si.Descendants().Where(t => t.Name.LocalName == "t").Select(t => t.Value)))
            .ToList();
    }

    private static string CellText(XElement cell, IReadOnlyList<string> sharedStrings)
    {
        var type = cell.Attribute("t")?.Value;
        if (type == "inlineStr")
            return string.Concat(cell.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value)).Trim();

        var value = cell.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value ?? "";
        if (type == "s" && int.TryParse(value, out var sharedIndex) && sharedIndex >= 0 && sharedIndex < sharedStrings.Count)
            return sharedStrings[sharedIndex].Trim();

        return value.Trim();
    }

    private static int CellIndex(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
            return 0;

        var letters = new string(reference.TakeWhile(char.IsLetter).ToArray());
        var index = 0;
        foreach (var c in letters)
            index = index * 26 + (char.ToUpperInvariant(c) - 'A' + 1);

        return Math.Max(0, index - 1);
    }

    internal static string NormalizeHeader(string value)
    {
        var normalized = (value ?? "").Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var c in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark && char.IsLetterOrDigit(c))
                sb.Append(char.ToUpperInvariant(c));
        }

        return sb.ToString();
    }

    private sealed record WorkbookSheet(string Name, string Path, bool Hidden);
}
