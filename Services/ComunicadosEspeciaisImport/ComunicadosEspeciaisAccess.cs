using System.Security.Claims;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

internal static class ComunicadosEspeciaisAccess
{
    /// <summary>Acesso ao editor de templates: apenas Senha_Nivel = 0.</summary>
    public static bool CanManageTemplates(ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true)
            return false;

        var nivelRaw = user.FindFirst("nivel")?.Value;
        if (int.TryParse(nivelRaw, out var nivel))
            return nivel == 0;

        // Tokens antigos sem claim nivel: admin equivale a nivel 0 no login atual.
        return user.IsInRole("admin");
    }

    public static bool CanImport(ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true)
            return false;

        return user.IsInRole("admin") || user.IsInRole("operadora");
    }
}
