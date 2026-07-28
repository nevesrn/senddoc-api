namespace RunHapvidaPortalEntrada;

internal static class HapvidaPortalPipeline
{
    public static string ResolvePsTemplate(string raiz, string nomeArquivo)
    {
        var empresa = nomeArquivo.Length > 0 ? char.ToUpperInvariant(nomeArquivo[0]) : 'H';
        var file = empresa switch
        {
            'H' => "HAPVIDA_BOL_ESP_EMAIL_HAPVIDA_FINAL.ps",
            'I' => "HAPVIDA_BOL_ESP_EMAIL_NDISP_FINAL.ps",
            'C' => "HAPVIDA_BOL_ESP_EMAIL_CCG_FINAL.ps",
            'P' => "HAPVIDA_BOL_ESP_EMAIL_CLINIPAM_FINAL.ps",
            'N' => "HAPVIDA_BOL_ESP_EMAIL_NDIMG_FINAL.ps",
            _ => "HAPVIDA_BOL_ESP_EMAIL_HAPVIDA_FINAL.ps"
        };

        var path = Path.Combine(raiz.TrimEnd('\\', '/'), "resource", file);
        if (!File.Exists(path))
            throw new FileNotFoundException("Template .ps nao encontrado.", path);

        return path;
    }

    public static bool IsRawSourceFile(string path)
    {
        var name = Path.GetFileName(path);
        if (!name.EndsWith(".TXT", StringComparison.OrdinalIgnoreCase)) return false;
        if (name.Contains("_entrada", StringComparison.OrdinalIgnoreCase)) return false;
        if (name.Contains("_processado", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    public static bool IsEntradaFile(string path)
        => Path.GetFileName(path).Contains("_entrada", StringComparison.OrdinalIgnoreCase);

    public static string BaseFromRaw(string rawPath)
        => Path.GetFileNameWithoutExtension(rawPath);

    public static string BaseFromEntrada(string entradaPath)
    {
        var name = Path.GetFileNameWithoutExtension(entradaPath);
        const string suffix = "_entrada";
        if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return name[..^suffix.Length];
        return name;
    }

    public static string OriginalTxtName(string baseName) => baseName + ".TXT";
}
