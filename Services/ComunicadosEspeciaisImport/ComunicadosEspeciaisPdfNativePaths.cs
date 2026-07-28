using System.Runtime.InteropServices;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

internal static class ComunicadosEspeciaisPdfNativePaths
{
    public static string ResolveDinkNativeDirectory(IConfiguration configuration, string webRoot, string contentRoot)
    {
        var configured = configuration.GetSection("CertificadoComunicadoNovo:DinkToPdf:NativePath").Value;
        if (string.IsNullOrWhiteSpace(configured))
            configured = configuration.GetSection("Certificado:DinkToPdf:NativePath").Value;

        var arch = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win64" : "linux-x64";
        var libName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "libwkhtmltox.dll" : "libwkhtmltox.so";

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var norm = configured.Replace('/', Path.DirectorySeparatorChar);
            candidates.Add(Path.IsPathRooted(norm) ? norm : Path.Combine(contentRoot, norm));
        }

        candidates.Add(Path.Combine(webRoot, "tools", "wkhtmltox", arch));
        candidates.Add(Path.Combine(contentRoot, "wwwroot", "tools", "wkhtmltox", arch));

        foreach (var dir in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(Path.Combine(dir, libName)))
                return dir;
        }

        return candidates.FirstOrDefault() ?? Path.Combine(webRoot, "tools", "wkhtmltox", arch);
    }

    public static string ResolveHtmlOutDir(IConfiguration configuration, string webRoot, string contentRoot)
    {
        var configured = configuration.GetSection("CertificadoComunicadoNovo:HtmlOutDir").Value;
        if (string.IsNullOrWhiteSpace(configured))
            configured = configuration.GetSection("Certificado:HtmlOutDir").Value;

        if (string.IsNullOrWhiteSpace(configured))
            return Path.Combine(webRoot, "resources", "cert");

        var norm = configured.Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(norm))
            return norm;

        return Path.Combine(contentRoot, norm);
    }
}
