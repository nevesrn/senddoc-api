namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

/// <summary>
/// Agrupa linhas de inadimplencia (operadora + empresa + e-mail) e monta a tabela HTML.
/// Usado no release, preview de import e teste XLSX do editor de templates.
/// </summary>
internal static class ComunicadosEspeciaisInadimplenciaGrouping
{
    internal static readonly string[] RequiredSheetColumns =
    {
        "NOMEEMPRESA", "VENCIMENTO", "VALORORIGINAL"
    };

    internal sealed record RowData(
        SheetRow Row,
        string Operadora,
        string Empresa,
        string Vencimento,
        string ValorOriginal,
        string Email);

    internal static RowData Extract(SheetRow row) => new(
        row,
        ComunicadosEspeciaisRowHelpers.SheetValue(row, 0, "OPERADORA", "NOMEOPERADORA"),
        ComunicadosEspeciaisRowHelpers.SheetValue(row, 1, "EMPRESA", "RAZAOSOCIAL", "NOMEEMPRESA", "NOMEDAEMPRESA"),
        ComunicadosEspeciaisRowHelpers.FormatDateText(
            ComunicadosEspeciaisRowHelpers.SheetValue(row, 3, "VENCIMENTO", "DATAVENCIMENTO", "DATA")),
        ComunicadosEspeciaisRowHelpers.SheetValue(row, 4, "VALORORIGINAL", "VALOR", "VLORIGINAL", "VLPRINCIPAL"),
        ComunicadosEspeciaisRowHelpers.FirstEmail(row));

    internal static string GroupKey(string operadora, string empresa, string email) =>
        ComunicadosEspeciaisRowHelpers.NormalizeKey(operadora) + "|" +
        ComunicadosEspeciaisRowHelpers.NormalizeKey(empresa) + "|" +
        ComunicadosEspeciaisRowHelpers.NormalizeKey(email);

    internal static List<IGrouping<string, RowData>> GroupRows(IReadOnlyList<SheetRow> rows) =>
        rows.Select(Extract)
            .Where(x => !string.IsNullOrWhiteSpace(x.Empresa) && ComunicadosEspeciaisRowHelpers.HasAnyContact(x.Row))
            .GroupBy(x => GroupKey(
                x.Operadora,
                x.Empresa,
                ComunicadosEspeciaisRowHelpers.PrimaryContactKey(x.Row)))
            .ToList();

    internal static string BuildTabelaHtml(IEnumerable<RowData> group) =>
        ComunicadosEspeciaisVariableResolver.BuildInadimplenciaTabelaHtml(
            group.Select(x => (x.Vencimento, x.ValorOriginal)));

    internal static IReadOnlyList<RowData>? FindGroupForRowIndex(IReadOnlyList<SheetRow> rows, int rowIndex)
    {
        if (rows.Count == 0 || rowIndex < 0 || rowIndex >= rows.Count)
            return null;

        var target = Extract(rows[rowIndex]);
        if (string.IsNullOrWhiteSpace(target.Empresa) || !ComunicadosEspeciaisRowHelpers.HasAnyContact(rows[rowIndex]))
            return null;

        var key = GroupKey(
            target.Operadora,
            target.Empresa,
            ComunicadosEspeciaisRowHelpers.PrimaryContactKey(rows[rowIndex]));
        return GroupRows(rows).FirstOrDefault(g => g.Key == key)?.ToList();
    }
}
