namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

public sealed record ComunicadosEspeciaisReleaseItem(
    string Codigo,
    string Tipo,
    string NomeEmpresa,
    string? Cnpj,
    DateTime? DataRef,
    string Email,
    string Html,
    string CodigoExibicao,
    string NomeRemetente,
    string RemetenteEmail,
    string Subject,
    ComunicadosEspeciaisContactInfo? Contact = null);
