using System.Globalization;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

public sealed class ComunicadosEspeciaisVariableResolveOptions
{
    public bool PreviewMode { get; init; }
    public string? TabelaHtmlOverride { get; init; }
}

public static class ComunicadosEspeciaisVariableResolver
{
    public static Dictionary<string, string> Resolve(
        IReadOnlyList<ComunicadoEspecialTemplateVariableDto> variables,
        SheetRow? row,
        ComunicadosEspeciaisNdiSpOptions ndi,
        ComunicadosEspeciaisVariableResolveOptions? options = null)
    {
        options ??= new ComunicadosEspeciaisVariableResolveOptions();
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var variable in variables.OrderBy(v => v.SortOrder))
        {
            var key = variable.Placeholder?.Trim();
            if (string.IsNullOrWhiteSpace(key))
                continue;

            var value = ResolveOne(variable, row, ndi, options);
            result[key] = value;
        }

        if (row is not null)
        {
            ApplyOperadoraFromSheet(result, row, ndi);
            ApplyInadimplenciaColumnFallbacks(result, row);
        }

        return result;
    }

    /// <summary>
    /// Preenche placeholders usados no HTML legado (ex.: CONTRATO) mesmo quando a variavel ainda nao foi cadastrada no template.
    /// </summary>
    private static void ApplyInadimplenciaColumnFallbacks(Dictionary<string, string> result, SheetRow row)
    {
        EnsureColumnValue(result, "CONTRATO", row, 2, "CONTRATO", "NUMEROCONTRATO", "NRCONTRATO");
        EnsureColumnValue(result, "NOME", row, 1, "EMPRESA", "RAZAOSOCIAL", "NOMEEMPRESA", "NOMEDAEMPRESA");
    }

    private static void EnsureColumnValue(
        Dictionary<string, string> result,
        string placeholder,
        SheetRow row,
        int fallbackIndex,
        params string[] columnNames)
    {
        if (!string.IsNullOrWhiteSpace(result.GetValueOrDefault(placeholder)))
            return;

        var value = ComunicadosEspeciaisRowHelpers.SheetValue(row, fallbackIndex, columnNames);
        if (!string.IsNullOrWhiteSpace(value))
            result[placeholder] = value;
    }

    /// <summary>Coluna OPERADORA da planilha prevalece sobre config NdiSp (PDF, HTML e e-mail).</summary>
    public static void ApplyOperadoraFromSheet(
        Dictionary<string, string> result,
        SheetRow row,
        ComunicadosEspeciaisNdiSpOptions ndi)
    {
        var operadora = ComunicadosEspeciaisRowHelpers.ResolveOperadora(row, ndi);
        if (!string.IsNullOrWhiteSpace(operadora))
            result["operadora"] = operadora;
    }

    public static Dictionary<string, string> ResolveSample(
        string tipo,
        IReadOnlyList<ComunicadoEspecialTemplateVariableDto> variables,
        ComunicadosEspeciaisNdiSpOptions ndi)
    {
        if (variables.Count == 0)
            return ComunicadosEspeciaisTemplateValuesBuilder.BuildSampleValues(tipo, ndi);

        var result = Resolve(variables, null, ndi, new ComunicadosEspeciaisVariableResolveOptions { PreviewMode = true });
        foreach (var variable in variables)
        {
            var key = variable.Placeholder?.Trim();
            if (string.IsNullOrWhiteSpace(key))
                continue;

            if (!string.IsNullOrWhiteSpace(result.GetValueOrDefault(key)))
                continue;

            if (!string.IsNullOrWhiteSpace(variable.DefaultValue))
                result[key] = variable.DefaultValue!;
            else if (variable.Source.Equals("column", StringComparison.OrdinalIgnoreCase))
                result[key] = SampleForColumn(variable.ColumnName);
        }

        return result;
    }

    private static string ResolveOne(
        ComunicadoEspecialTemplateVariableDto variable,
        SheetRow? row,
        ComunicadosEspeciaisNdiSpOptions ndi,
        ComunicadosEspeciaisVariableResolveOptions options)
    {
        var source = variable.Source?.Trim().ToLowerInvariant() ?? "";
        return source switch
        {
            "column" => ResolveColumn(variable, row),
            "config" => ResolveConfig(variable.ConfigKey, ndi),
            "computed" => ResolveComputed(variable.ComputedKey, ndi, options),
            _ => variable.DefaultValue ?? ""
        };
    }

    private static string ResolveColumn(ComunicadoEspecialTemplateVariableDto variable, SheetRow? row)
    {
        if (row is null || string.IsNullOrWhiteSpace(variable.ColumnName))
            return variable.DefaultValue ?? "";

        var normalized = ComunicadosEspeciaisXlsxReader.NormalizeHeader(variable.ColumnName);
        if (row.ValuesByHeader.TryGetValue(normalized, out var direct) && !string.IsNullOrWhiteSpace(direct))
            return FormatIfDate(direct.Trim(), variable.ColumnName);

        var aliases = ExpandColumnAliases(variable.ColumnName);
        var value = ComunicadosEspeciaisRowHelpers.SheetValue(row, -1, aliases);
        if (!string.IsNullOrWhiteSpace(value))
            return FormatIfDate(value, variable.ColumnName);

        return variable.DefaultValue ?? "";
    }

    private static string ResolveConfig(string? configKey, ComunicadosEspeciaisNdiSpOptions ndi)
    {
        if (string.IsNullOrWhiteSpace(configKey))
            return "";

        return configKey.Trim().ToUpperInvariant() switch
        {
            "NOMEOPERADORA" => ndi.NomeOperadora,
            "ANS" => ndi.Ans,
            "CNPJOPERADORA" => ndi.CnpjOperadora,
            "REMETENTENOTIFICACAO" => ndi.RemetenteNotificacao,
            "REMETENTECOMUNICADO" => ndi.RemetenteComunicado,
            "PREFIXO" => ndi.Prefixo,
            _ => ""
        };
    }

    private static string ResolveComputed(
        string? computedKey,
        ComunicadosEspeciaisNdiSpOptions ndi,
        ComunicadosEspeciaisVariableResolveOptions options)
    {
        if (string.IsNullOrWhiteSpace(computedKey))
            return "";

        return computedKey.Trim().ToUpperInvariant() switch
        {
            "DATAATUAL" => DateTime.Now.ToString("dd 'de' MMMM 'de' yyyy", new CultureInfo("pt-BR")),
            "CARIMBO_PREVIEW" => "PREVIEW",
            "CARIMBO_RELEASE" => options.PreviewMode ? "PREVIEW" : "{{carimbo}}",
            "TABELA_INADIMPLENCIA" => options.TabelaHtmlOverride ?? BuildSampleTabela(),
            _ => ""
        };
    }

    public static string BuildInadimplenciaTabelaHtml(IEnumerable<(string Vencimento, string Valor)> rows)
    {
        const string p = "margin:0;color:#ffffff;";
        const string th =
            "border:1px solid #ffffff;padding:10px;text-align:left;font-weight:bold;" +
            "background-color:rgba(255,255,255,0.15);color:#ffffff;" +
            "font-family:Arial,Helvetica,sans-serif;font-size:14px;";
        const string td =
            "border:1px solid #ffffff;padding:8px;color:#ffffff;" +
            "font-family:Arial,Helvetica,sans-serif;font-size:14px;text-align:left;";

        var header =
            "<thead><tr>" +
            $"<th style=\"{th}\"><p style=\"{p}\">Vencimento</p></th>" +
            $"<th style=\"{th}\"><p style=\"{p}\">Valor Original</p></th>" +
            "</tr></thead>";

        var body = "<tbody>" + string.Concat(rows.Select(x =>
            "<tr>" +
            $"<td style=\"{td}\"><p style=\"{p}\">{ComunicadosEspeciaisRowHelpers.Html(x.Vencimento)}</p></td>" +
            $"<td style=\"{td}\"><p style=\"{p}\">{ComunicadosEspeciaisRowHelpers.Html(x.Valor)}</p></td>" +
            "</tr>")) + "</tbody>";

        return header + body;
    }

    private static string BuildSampleTabela() =>
        BuildInadimplenciaTabelaHtml(new[] { ("10/01/2026", "R$ 1.234,56") });

    private static bool IsDateColumn(string? columnName)
    {
        if (string.IsNullOrWhiteSpace(columnName))
            return false;

        return ComunicadosEspeciaisXlsxReader.NormalizeHeader(columnName) switch
        {
            "DATA" or "DATAADESAO" or "DATAREF" or "DATAREFERENCIA" or "VENCIMENTO" or "DATAVENCIMENTO" => true,
            _ => false
        };
    }

    private static string FormatIfDate(string value, string? columnName) =>
        IsDateColumn(columnName)
            ? ComunicadosEspeciaisRowHelpers.FormatDateText(value)
            : value;

    private static string SampleForColumn(string? columnName)
    {
        var key = ComunicadosEspeciaisXlsxReader.NormalizeHeader(columnName ?? "");
        return key switch
        {
            "NOMEEMPRESA" or "RAZAOSOCIAL" or "EMPRESA" => "EMPRESA EXEMPLO LTDA",
            "CNPJ" or "CPF" or "CPFCNPJ" => "12.345.678/0001-99",
            "OPERADORA" => "OPERADORA EXEMPLO",
            "ASSUNTO" => "NOTIFICACAO DE ATUALIZACAO DE CADASTRO",
            "PRAZO" => "15 dias uteis",
            "ENCAMINHARPARA" => "cadastro@exemplo.com.br",
            "VENCIMENTO" => "10/01/2026",
            "VALORORIGINAL" => "R$ 1.234,56",
            "CONTRATO" => "1234567890",
            "DATAADESAO" or "DATA" => "01/01/2020",
            _ => $"[{columnName}]"
        };
    }

    private static string[] ExpandColumnAliases(string columnName)
    {
        var normalized = ComunicadosEspeciaisXlsxReader.NormalizeHeader(columnName);
        return normalized switch
        {
            "NOMEEMPRESA" => new[] { "NOMEEMPRESA", "RAZAOSOCIAL", "EMPRESA", "NOMEDAEMPRESA" },
            "RAZAOSOCIAL" => new[] { "RAZAOSOCIAL", "EMPRESA", "NOMEEMPRESA", "NOMEDAEMPRESA" },
            "CNPJ" => new[] { "CNPJ", "CPF", "CPFCNPJ", "CPF/CNPJ" },
            "DATAADESAO" => new[] { "DATAADESAO", "DATA", "DATAREF", "DATAREFERENCIA" },
            "VENCIMENTO" => new[] { "VENCIMENTO", "DATAVENCIMENTO", "DATA" },
            "VALORORIGINAL" => new[] { "VALORORIGINAL", "VALOR", "VLORIGINAL", "VLPRINCIPAL" },
            "CONTRATO" => new[] { "CONTRATO", "NUMEROCONTRATO", "NRCONTRATO" },
            "ENCAMINHARPARA" => new[] { "ENCAMINHARPARA", "ENCAMINHAR PARA", "ENCAMINHAR" },
            "ASSUNTO" => new[] { "ASSUNTO", "TITULO", "COMUNICADO" },
            "OPERADORA" => new[] { "OPERADORA", "NOMEOPERADORA" },
            _ => new[] { columnName }
        };
    }
}
