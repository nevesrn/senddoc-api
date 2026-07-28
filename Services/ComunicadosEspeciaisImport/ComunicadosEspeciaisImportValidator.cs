namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

internal static class ComunicadosEspeciaisImportValidator
{
    public static ImportValidationResult Validate(
        byte[] fileBytes,
        string tipo,
        int maxRows,
        IReadOnlyList<ComunicadoEspecialTemplateVariableDto>? templateVariables = null)
    {
        var errors = new List<string>();
        var normalizedTarget = NormalizeImportTarget(tipo);
        if (normalizedTarget is null)
        {
            errors.Add("Layout invalido. Use INADIMPLENCIA, IMOTIVADO, COMUNICADO ou o apelido de um template ativo.");
            return new ImportValidationResult(false, errors, Array.Empty<SheetRow>(), Array.Empty<string>());
        }

        var sheetKey = SheetReadKey(normalizedTarget);
        IReadOnlyList<string> headerKeys;
        IReadOnlyList<SheetRow> rows;
        try
        {
            headerKeys = ComunicadosEspeciaisXlsxReader.ReadHeaderKeys(fileBytes, sheetKey);
            rows = ComunicadosEspeciaisXlsxReader.ReadSheet(fileBytes, sheetKey);
        }
        catch (Exception ex)
        {
            errors.Add("Nao foi possivel ler o XLSX: " + ex.Message);
            return new ImportValidationResult(false, errors, Array.Empty<SheetRow>(), Array.Empty<string>());
        }

        if (headerKeys.Count == 0)
            errors.Add("Planilha sem cabecalho.");

        var required = BuildRequiredColumns(normalizedTarget, templateVariables);
        var headerSet = new HashSet<string>(headerKeys, StringComparer.OrdinalIgnoreCase);
        foreach (var col in required)
        {
            if (!headerSet.Contains(col))
                errors.Add($"Coluna obrigatoria ausente: {col}");
        }

        if (rows.Count == 0)
            errors.Add("Planilha sem linhas de dados (a partir da linha 2).");

        if (rows.Count > maxRows)
            errors.Add($"Quantidade maxima de linhas excedida ({rows.Count}/{maxRows}).");

        return new ImportValidationResult(errors.Count == 0, errors, rows, headerKeys);
    }

    public static ImportValidationResult Validate(byte[] fileBytes, string tipo, int maxRows) =>
        Validate(fileBytes, tipo, maxRows, null);

    private static IReadOnlyList<string> BuildRequiredColumns(
        string normalizedTipo,
        IReadOnlyList<ComunicadoEspecialTemplateVariableDto>? templateVariables)
    {
        if (templateVariables is null or { Count: 0 })
        {
            return ComunicadosEspeciaisSpreadsheetSchema.GetRequiredColumnNames(normalizedTipo);
        }

        var set = new HashSet<string>(ComunicadosEspeciaisSpreadsheetSchema.ContactColumns, StringComparer.OrdinalIgnoreCase);

        if (normalizedTipo.Equals("INADIMPLENCIA", StringComparison.OrdinalIgnoreCase))
        {
            set.Add("LOTE");
            set.Add("OPERADORA");
            foreach (var col in ComunicadosEspeciaisInadimplenciaGrouping.RequiredSheetColumns)
                set.Add(col);
        }
        else if (normalizedTipo.Equals("IMOTIVADO", StringComparison.OrdinalIgnoreCase))
        {
            set.Add("LOTE");
            set.Add("OPERADORA");
        }

        foreach (var variable in templateVariables)
        {
            if (!variable.Required)
                continue;
            if (!variable.Source.Equals("column", StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.IsNullOrWhiteSpace(variable.ColumnName))
                continue;

            set.Add(ComunicadosEspeciaisXlsxReader.NormalizeHeader(variable.ColumnName));
        }

        return set.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string? NormalizeImportTarget(string? tipo)
    {
        var legacy = NormalizeTipo(tipo);
        if (legacy is not null)
            return legacy;

        return ComunicadosEspeciaisTemplateApelido.NormalizeApelido(tipo);
    }

    public static string SheetReadKey(string importTarget) =>
        ComunicadosEspeciaisTemplateApelido.IsLegacyImportTipo(importTarget)
            ? importTarget
            : "GENERIC";

    public static string? NormalizeTipo(string? tipo)
    {
        if (string.IsNullOrWhiteSpace(tipo))
            return null;

        var t = tipo.Trim().ToUpperInvariant();
        return t switch
        {
            "INADIMPLENCIA" or "INADIMPLÊNCIA" => "INADIMPLENCIA",
            "IMOTIVADO" or "IMOTIVADA" => "IMOTIVADO",
            "COMUNICADO" or "COMUNICADOS" => "COMUNICADO",
            _ => t is "INADIMPLENCIA" or "IMOTIVADO" or "COMUNICADO" ? t : null
        };
    }
}
