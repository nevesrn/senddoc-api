namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

internal static class ComunicadosEspeciaisTemplateUrls
{
    private const string DefaultPublicBaseUrl = "https://portalenvios.globalprinter.com.br";

    public static string ResolvePublicBaseUrl(IConfiguration configuration)
    {
        var configured = configuration["ComunicadosEspeciaisTemplates:PublicBaseUrl"]?.Trim();
        return string.IsNullOrWhiteSpace(configured)
            ? DefaultPublicBaseUrl
            : configured.TrimEnd('/');
    }

    public static string TemplateImageUrl(string publicBaseUrl, string fileName) =>
        $"{publicBaseUrl.TrimEnd('/')}/templates/images/{fileName}";
}
