using System.Security.Claims;

namespace SendDoc.Api.Services.Telegramas;

internal static class TelegramaAccess
{
    public const int NivelTelegrama = 4;

    public static bool CanAccess(ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true)
            return false;

        var nivelRaw = user.FindFirst("nivel")?.Value;
        if (int.TryParse(nivelRaw, out var nivel))
            return nivel is 0 or NivelTelegrama;

        return user.IsInRole("admin") || user.IsInRole("telegrama");
    }

    public static int? GetNivel(ClaimsPrincipal? user)
    {
        var nivelRaw = user?.FindFirst("nivel")?.Value;
        return int.TryParse(nivelRaw, out var nivel) ? nivel : null;
    }
}
