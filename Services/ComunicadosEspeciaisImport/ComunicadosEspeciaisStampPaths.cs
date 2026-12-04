namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

internal static class ComunicadosEspeciaisStampPaths
{
    public static string PreStampBlobPath(long loteId, string codigo, string stampPrefix) =>
        $"{NormalizePrefix(stampPrefix)}/{loteId}/{codigo}.json";

    private static string NormalizePrefix(string prefix)
    {
        var trimmed = prefix.Trim().Trim('/');
        return string.IsNullOrWhiteSpace(trimmed) ? "COMUNICADOS/IMPORT/STAMP" : trimmed;
    }
}
