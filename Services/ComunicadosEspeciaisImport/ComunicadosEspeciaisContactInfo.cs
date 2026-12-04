namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

public sealed record ComunicadosEspeciaisContactInfo(
    string? Email2,
    string? Email3,
    string? Whatsapp1,
    string? Whatsapp2,
    string? Logradouro,
    string? Numero,
    string? Bairro,
    string? Cidade,
    string? Uf,
    string? Cep)
{
    public ComunicadosEspeciaisContactInfo WithoutWhatsApp() =>
        this with { Whatsapp1 = null, Whatsapp2 = null };
}
