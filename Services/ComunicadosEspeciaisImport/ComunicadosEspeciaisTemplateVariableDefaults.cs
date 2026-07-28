namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

public static class ComunicadosEspeciaisTemplateVariableDefaults
{
    /// <summary>Mapeamento legado dos HTMLs seed (NOME, nomeempesa, etc.). So para templates importados do disco.</summary>
    public static IReadOnlyList<ComunicadoEspecialTemplateVariableDto> LegacyForTipo(string tipo) => ForTipo(tipo);

    public static IReadOnlyList<ComunicadoEspecialTemplateVariableDto> ForTipo(string tipo)
    {
        return tipo.ToUpperInvariant() switch
        {
            "INADIMPLENCIA" => Inadimplencia(),
            "IMOTIVADO" => Imotivado(),
            "COMUNICADO" => Comunicado(),
            _ => Array.Empty<ComunicadoEspecialTemplateVariableDto>()
        };
    }

    private static IReadOnlyList<ComunicadoEspecialTemplateVariableDto> Inadimplencia() =>
        new List<ComunicadoEspecialTemplateVariableDto>
        {
            V("operadora", "column", columnName: "OPERADORA", order: 1),
            V("NOME", "column", columnName: "NOMEEMPRESA", required: true, order: 2),
            V("CONTRATO", "column", columnName: "CONTRATO", order: 3),
            V("ans", "config", configKey: "Ans", order: 4),
            V("TABELA", "computed", computedKey: "TABELA_INADIMPLENCIA", order: 5),
            V("carimbo", "computed", computedKey: "CARIMBO_RELEASE", order: 6)
        };

    private static IReadOnlyList<ComunicadoEspecialTemplateVariableDto> Imotivado() =>
        new List<ComunicadoEspecialTemplateVariableDto>
        {
            V("empresa", "column", columnName: "RAZAOSOCIAL", required: true, order: 1),
            V("cpf", "column", columnName: "CNPJ", required: true, order: 2),
            V("data", "column", columnName: "DATAADESAO", order: 3),
            V("dataatual", "computed", computedKey: "DATAATUAL", order: 4),
            V("operadora", "column", columnName: "OPERADORA", order: 5),
            V("cnpjoper", "config", configKey: "CnpjOperadora", order: 6),
            V("ans", "config", configKey: "Ans", order: 7),
            V("carimbo", "computed", computedKey: "CARIMBO_RELEASE", order: 8)
        };

    private static IReadOnlyList<ComunicadoEspecialTemplateVariableDto> Comunicado() =>
        new List<ComunicadoEspecialTemplateVariableDto>
        {
            V("operadora", "column", columnName: "OPERADORA", order: 1),
            V("nomeempesa", "column", columnName: "RAZAOSOCIAL", required: true, order: 2),
            V("nomeempresa", "column", columnName: "RAZAOSOCIAL", order: 3),
            V("nomedaempresa", "column", columnName: "RAZAOSOCIAL", order: 4),
            V("assunto", "column", columnName: "ASSUNTO", required: true, order: 5),
            V("prazo", "column", columnName: "PRAZO", required: true, order: 6),
            V("encaminhar", "column", columnName: "ENCAMINHARPARA", required: true, order: 7),
            V("carimbo", "computed", computedKey: "CARIMBO_RELEASE", order: 8)
        };

    private static ComunicadoEspecialTemplateVariableDto V(
        string placeholder,
        string source,
        string? columnName = null,
        string? configKey = null,
        string? computedKey = null,
        bool required = false,
        int order = 0) =>
        new(null, placeholder, source, columnName, configKey, computedKey, null, required, order);
}
