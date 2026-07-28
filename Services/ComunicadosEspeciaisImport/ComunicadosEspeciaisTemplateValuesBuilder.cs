using System.Globalization;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

internal static class ComunicadosEspeciaisTemplateValuesBuilder
{
    public static IReadOnlyList<string> GetKnownPlaceholders(string tipo) =>
        tipo switch
        {
            "INADIMPLENCIA" => new[] { "operadora", "NOME", "CONTRATO", "TABELA", "ans", "carimbo" },
            "IMOTIVADO" => new[] { "empresa", "cpf", "cnpjoper", "data", "dataatual", "operadora", "ans", "carimbo" },
            "COMUNICADO" => new[] { "operadora", "nomeempresa", "nomeempesa", "nomedaempresa", "assunto", "prazo", "encaminhar", "carimbo" },
            _ => Array.Empty<string>()
        };

    public static Dictionary<string, string> BuildSampleValues(string tipo, ComunicadosEspeciaisNdiSpOptions ndi)
    {
        var pt = new CultureInfo("pt-BR");
        return tipo switch
        {
            "INADIMPLENCIA" => new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["operadora"] = ndi.NomeOperadora,
                ["NOME"] = "EMPRESA EXEMPLO LTDA",
                ["CONTRATO"] = "1234567890",
                ["TABELA"] = ComunicadosEspeciaisVariableResolver.BuildInadimplenciaTabelaHtml(
                    new[] { ("10/01/2026", "R$ 1.234,56") }),
                ["ans"] = ndi.Ans,
                ["carimbo"] = "PREVIEW"
            },
            "IMOTIVADO" => new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["empresa"] = "EMPRESA EXEMPLO LTDA",
                ["cpf"] = "12.345.678/0001-99",
                ["cnpjoper"] = ndi.CnpjOperadora,
                ["data"] = "01/01/2020",
                ["dataatual"] = DateTime.Now.ToString("dd 'de' MMMM 'de' yyyy", pt),
                ["operadora"] = ndi.NomeOperadora,
                ["ans"] = ndi.Ans,
                ["carimbo"] = "PREVIEW"
            },
            "COMUNICADO" => new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["operadora"] = ndi.NomeOperadora,
                ["nomedaempresa"] = "EMPRESA EXEMPLO LTDA",
                ["nomeempresa"] = "EMPRESA EXEMPLO LTDA",
                ["nomeempesa"] = "EMPRESA EXEMPLO LTDA",
                ["assunto"] = "NOTIFICACAO DE ATUALIZACAO DE CADASTRO",
                ["prazo"] = "15 dias uteis",
                ["encaminhar"] = "cadastro@exemplo.com.br",
                ["carimbo"] = "PREVIEW"
            },
            _ => new Dictionary<string, string>(StringComparer.Ordinal)
        };
    }

    public static Dictionary<string, string> BuildValuesFromRow(
        string tipo,
        SheetRow row,
        ComunicadosEspeciaisNdiSpOptions ndi)
    {
        return tipo switch
        {
            "INADIMPLENCIA" => BuildInadimplencia(row, ndi),
            "IMOTIVADO" => BuildImotivado(row, ndi),
            "COMUNICADO" => BuildComunicado(row, ndi),
            _ => BuildSampleValues(tipo, ndi)
        };
    }

    private static Dictionary<string, string> BuildInadimplencia(SheetRow row, ComunicadosEspeciaisNdiSpOptions ndi)
    {
        var empresa = ComunicadosEspeciaisRowHelpers.SheetValue(row, 1, "EMPRESA", "RAZAOSOCIAL", "NOMEEMPRESA", "NOMEDAEMPRESA");
        var contrato = ComunicadosEspeciaisRowHelpers.SheetValue(row, 2, "CONTRATO", "NUMEROCONTRATO", "NRCONTRATO");
        var vencimento = ComunicadosEspeciaisRowHelpers.FormatDateText(
            ComunicadosEspeciaisRowHelpers.SheetValue(row, 3, "VENCIMENTO", "DATAVENCIMENTO", "DATA"));
        var valor = ComunicadosEspeciaisRowHelpers.SheetValue(row, 4, "VALORORIGINAL", "VALOR", "VLORIGINAL", "VLPRINCIPAL");
        var operadora = ComunicadosEspeciaisRowHelpers.ResolveOperadora(row, ndi);
        var tabela = ComunicadosEspeciaisVariableResolver.BuildInadimplenciaTabelaHtml(
            new[] { (vencimento, valor) });

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["operadora"] = operadora,
            ["NOME"] = empresa,
            ["CONTRATO"] = contrato,
            ["TABELA"] = tabela,
            ["ans"] = ndi.Ans,
            ["carimbo"] = "PREVIEW"
        };
    }

    private static Dictionary<string, string> BuildImotivado(SheetRow row, ComunicadosEspeciaisNdiSpOptions ndi)
    {
        var empresa = ComunicadosEspeciaisRowHelpers.SheetValue(row, 1, "EMPRESA", "RAZAOSOCIAL", "NOMEEMPRESA", "NOMEDAEMPRESA");
        var cpfCnpj = ComunicadosEspeciaisRowHelpers.SheetValue(row, 2, "CPF", "CNPJ", "CPFCNPJ", "CPF/CNPJ");
        var data = ComunicadosEspeciaisRowHelpers.FormatDateText(
            ComunicadosEspeciaisRowHelpers.SheetValue(row, 3, "DATA", "DATAADESAO", "DATAREF", "DATAREFERENCIA"));

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["empresa"] = empresa,
            ["cpf"] = cpfCnpj,
            ["cnpjoper"] = ndi.CnpjOperadora,
            ["data"] = data,
            ["dataatual"] = DateTime.Now.ToString("dd 'de' MMMM 'de' yyyy", new CultureInfo("pt-BR")),
            ["operadora"] = ComunicadosEspeciaisRowHelpers.ResolveOperadora(row, ndi),
            ["ans"] = ndi.Ans,
            ["carimbo"] = "PREVIEW"
        };
    }

    private static Dictionary<string, string> BuildComunicado(SheetRow row, ComunicadosEspeciaisNdiSpOptions ndi)
    {
        var operadora = ComunicadosEspeciaisRowHelpers.ResolveOperadora(row, ndi);

        var empresa = ComunicadosEspeciaisRowHelpers.SheetValue(row, 1, "EMPRESA", "RAZAOSOCIAL", "NOMEEMPRESA", "NOMEDAEMPRESA");
        var assunto = ComunicadosEspeciaisRowHelpers.SheetValue(row, 2, "ASSUNTO", "TITULO", "COMUNICADO");
        if (string.IsNullOrWhiteSpace(assunto))
            assunto = "NOTIFICACAO DE ATUALIZACAO DE CADASTRO";

        var prazo = ComunicadosEspeciaisRowHelpers.SheetValue(row, -1, "PRAZO");
        var encaminhar = ComunicadosEspeciaisRowHelpers.SheetValue(row, -1, "ENCAMINHARPARA", "ENCAMINHAR PARA", "ENCAMINHAR");

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["operadora"] = operadora,
            ["nomedaempresa"] = empresa,
            ["nomeempresa"] = empresa,
            ["nomeempesa"] = empresa,
            ["assunto"] = assunto,
            ["prazo"] = prazo,
            ["encaminhar"] = encaminhar,
            ["carimbo"] = "PREVIEW"
        };
    }
}
