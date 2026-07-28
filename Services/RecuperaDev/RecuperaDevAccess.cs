using System.Security.Claims;

namespace SendDoc.Api.Services.RecuperaDev;

internal static class RecuperaDevAccess
{
    /// <summary>Pedidos Recupera: apenas Senha_Nivel = 0 (admin).</summary>
    public static bool IsAdmin(ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true)
            return false;

        var nivelRaw = user.FindFirst("nivel")?.Value;
        if (int.TryParse(nivelRaw, out var nivel))
            return nivel == 0;

        return user.IsInRole("admin");
    }

    public static string GetUserEmail(ClaimsPrincipal? user)
        => user?.Identity?.Name ?? user?.FindFirst(ClaimTypes.Name)?.Value ?? "desconhecido";
}
