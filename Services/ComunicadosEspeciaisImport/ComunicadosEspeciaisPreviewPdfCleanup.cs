namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

internal static class ComunicadosEspeciaisPreviewPdfCleanup
{
    public static void CleanupDraftArtifacts(Guid draftId, string htmlOutDir)
    {
        if (string.IsNullOrWhiteSpace(htmlOutDir))
            return;

        var stem = $"PREVIEW-{draftId:N}";
        DeleteIfExists(Path.Combine(htmlOutDir, stem + ".pdf"));
        DeleteIfExists(Path.Combine(htmlOutDir, stem + ".html"));
    }

    public static void CleanupSharedConversionArtifacts(string htmlOutDir)
    {
        if (string.IsNullOrWhiteSpace(htmlOutDir) || !Directory.Exists(htmlOutDir))
            return;

        DeleteIfExists(Path.Combine(htmlOutDir, "last_html_dink_source.html"));

        foreach (var file in Directory.EnumerateFiles(htmlOutDir, "dink_*.html"))
            DeleteIfExists(file);

        foreach (var file in Directory.EnumerateFiles(htmlOutDir, "tmp_*.html"))
            DeleteIfExists(file);
    }

    private static void DeleteIfExists(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // best effort
        }
    }
}
