namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

/// <summary>
/// Esquema da planilha XLSX por tipo de entrada (COMUNICADO, IMOTIVADO, INADIMPLENCIA).
/// Novos templates usam estas colunas como origem das variaveis — nao os placeholders do HTML legado.
/// </summary>
public static class ComunicadosEspeciaisSpreadsheetSchema
{
    public static readonly IReadOnlyList<string> ContactColumns = new[]
    {
        "EMAIL1", "EMAIL2", "EMAIL3", "WHATSAPP1", "WHATSAPP2",
        "LOGRADOURO", "NUMERO", "BAIRRO", "CIDADE", "UF", "CEP"
    };

    private static readonly IReadOnlyDictionary<string, SpreadsheetTipoDef> ByTipo =
        new Dictionary<string, SpreadsheetTipoDef>(StringComparer.OrdinalIgnoreCase)
        {
            ["COMUNICADO"] = new(
                new[]
                {
                    Col("OPERADORA", required: true),
                    Col("RAZAOSOCIAL", required: true),
                    Col("ASSUNTO", required: true),
                    Col("PRAZO", required: true),
                    Col("ENCAMINHARPARA", required: true)
                },
                false),
            ["IMOTIVADO"] = new(
                new[]
                {
                    Col("OPERADORA", required: true),
                    Col("RAZAOSOCIAL", required: true),
                    Col("CNPJ", required: true),
                    Col("DATAADESAO", required: true)
                },
                true),
            ["INADIMPLENCIA"] = new(
                new[]
                {
                    Col("OPERADORA", required: true),
                    Col("NOMEEMPRESA", required: true),
                    Col("CONTRATO", required: false),
                    Col("VENCIMENTO", required: true),
                    Col("VALORORIGINAL", required: true)
                },
                true)
        };

    public static IReadOnlyList<string> GetDataColumnNames(string tipo) =>
        GetDef(tipo).DataColumns.Select(c => c.Name).ToList();

    public static IReadOnlyList<string> GetRequiredColumnNames(string tipo)
    {
        var def = GetDef(tipo);
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in def.DataColumns.Where(c => c.Required))
            set.Add(col.Name);
        foreach (var col in ContactColumns)
            set.Add(col);
        if (def.IncludeLote)
            set.Add("LOTE");
        return set.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Variaveis iniciais para template novo: uma entrada por coluna de dados da planilha + calculados do sistema.
    /// </summary>
    public static IReadOnlyList<ComunicadoEspecialTemplateVariableDto> VariablesForNewTemplate(string tipo)
    {
        var normalized = ComunicadosEspeciaisImportValidator.NormalizeTipo(tipo)
            ?? throw new ArgumentException("Tipo invalido: " + tipo, nameof(tipo));

        var def = GetDef(normalized);
        var list = new List<ComunicadoEspecialTemplateVariableDto>();
        var order = 1;

        foreach (var col in def.DataColumns)
        {
            list.Add(new ComunicadoEspecialTemplateVariableDto(
                null,
                PlaceholderFromColumn(col.Name),
                "column",
                col.Name,
                null,
                null,
                null,
                col.Required,
                order++));
        }

        if (normalized.Equals("INADIMPLENCIA", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new ComunicadoEspecialTemplateVariableDto(
                null, "TABELA", "computed", null, null, "TABELA_INADIMPLENCIA", null, false, order++));
        }

        list.Add(new ComunicadoEspecialTemplateVariableDto(
            null, "carimbo", "computed", null, null, "CARIMBO_RELEASE", null, false, order));

        return list;
    }

    public static string PlaceholderFromColumn(string columnName) =>
        ComunicadosEspeciaisXlsxReader.NormalizeHeader(columnName).ToLowerInvariant();

    private static SpreadsheetTipoDef GetDef(string tipo)
    {
        var normalized = ComunicadosEspeciaisImportValidator.NormalizeTipo(tipo)
            ?? throw new ArgumentException("Tipo invalido: " + tipo, nameof(tipo));
        if (!ByTipo.TryGetValue(normalized, out var def))
            throw new ArgumentException("Tipo sem esquema de planilha: " + tipo, nameof(tipo));
        return def;
    }

    private static SpreadsheetColumn Col(string name, bool required) => new(name, required);

    private sealed record SpreadsheetColumn(string Name, bool Required);

    private sealed record SpreadsheetTipoDef(IReadOnlyList<SpreadsheetColumn> DataColumns, bool IncludeLote);
}
