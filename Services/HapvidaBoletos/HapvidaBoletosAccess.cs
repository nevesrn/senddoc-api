using System.Security.Claims;

namespace SendDoc.Api.Services.HapvidaBoletos;

internal static class HapvidaBoletosAccess
{
    /// <summary>Boletos e aprovacao de remessas: Senha_Nivel 0 ou 4.</summary>
    public static bool CanGeneratePdf(ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true)
            return false;

        var nivelRaw = user.FindFirst("nivel")?.Value;
        if (int.TryParse(nivelRaw, out var nivel))
            return nivel is 0 or 4;

        return user.IsInRole("admin");
    }

    /// <summary>Importar template .ps: apenas e-mail autorizado.</summary>
    public static bool CanUploadPsTemplate(ClaimsPrincipal? user, string allowedEmail)
    {
        if (user?.Identity?.IsAuthenticated != true)
            return false;

        if (string.IsNullOrWhiteSpace(allowedEmail))
            return false;

        var email = GetUserEmail(user);
        return string.Equals(email.Trim(), allowedEmail.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public static string GetUserEmail(ClaimsPrincipal? user)
        => user?.Identity?.Name ?? user?.FindFirst(ClaimTypes.Name)?.Value ?? string.Empty;
}
