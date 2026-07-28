namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

public sealed class ComunicadosEspeciaisNdiSpOptions
{
    public string NomeOperadora { get; init; } = "NOTRE DAME INTERMEDICA SAUDE S.A.";
    public string Ans { get; init; } = "35.901-7";
    public string CnpjOperadora { get; init; } = "44.649.812/0001-38";
    public string RemetenteNotificacao { get; init; } = "notificacao.notredamesp@hapvida.com.br";
    public string RemetenteComunicado { get; init; } = "comunicado@hapvida.com.br";
    public string Prefixo { get; init; } = "CRI";

    public static ComunicadosEspeciaisNdiSpOptions From(IConfigurationSection section) => new()
    {
        NomeOperadora = section["NomeOperadora"] ?? "NOTRE DAME INTERMEDICA SAUDE S.A.",
        Ans = section["Ans"] ?? "35.901-7",
        CnpjOperadora = section["CnpjOperadora"] ?? "44.649.812/0001-38",
        RemetenteNotificacao = section["RemetenteNotificacao"] ?? "notificacao.notredamesp@hapvida.com.br",
        RemetenteComunicado = section["RemetenteComunicado"] ?? "comunicado@hapvida.com.br",
        Prefixo = section["Prefixo"] ?? "CRI"
    };
}
