using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

internal static class ComunicadosEspeciaisAccess
{
    /// <summary>
    /// Editores extras de template de comunicado (sem Senha_Nivel = 0).
    /// Config <c>ComunicadosEspeciaisTemplates:Editors</c> pode ampliar a lista.
    /// </summary>
    private static readonly string[] DefaultEditors =
    {
        "luiz.santos3@hapvida.com.br"
    };

    /// <summary>
    /// Editor de templates: Senha_Nivel = 0 (acesso total) ou e-mail na lista de editores.
    /// Nao concede as demais telas de admin.
    /// </summary>
    public static bool CanManageTemplates(HttpContext ctx)
        => CanManageTemplates(ctx.User, ctx.RequestServices.GetService<IConfiguration>());

    public static bool CanManageTemplates(ClaimsPrincipal? user, IConfiguration? config)
    {
        if (user?.Identity?.IsAuthenticated != true)
            return false;

        var nivelRaw = user.FindFirst("nivel")?.Value;
        if (int.TryParse(nivelRaw, out var nivel) && nivel == 0)
            return true;

        if (!int.TryParse(nivelRaw, out _) && user.IsInRole("admin"))
            return true;

        return IsTemplateEditorEmail(GetEmail(user), config);
    }

    public static bool IsTemplateEditorEmail(string? email, IConfiguration? config)
    {
        if (string.IsNullOrWhiteSpace(email))
            return false;

        email = email.Trim();
        foreach (var allowed in DefaultEditors)
        {
            if (string.Equals(allowed, email, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        var extra = config?.GetSection("ComunicadosEspeciaisTemplates:Editors").GetChildren();
        if (extra is null)
            return false;

        foreach (var item in extra)
        {
            var value = item.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(value)
                && string.Equals(value, email, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static bool CanImport(ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true)
            return false;

        return user.IsInRole("admin") || user.IsInRole("operadora");
    }

    private static string? GetEmail(ClaimsPrincipal user)
        => user.Identity?.Name
           ?? user.FindFirst(ClaimTypes.Name)?.Value
           ?? user.FindFirst(ClaimTypes.Email)?.Value
           ?? user.FindFirst("unique_name")?.Value
           ?? user.FindFirst("email")?.Value;
}
