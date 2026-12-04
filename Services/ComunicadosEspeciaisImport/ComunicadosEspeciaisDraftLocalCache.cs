namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

internal static class ComunicadosEspeciaisDraftLocalCache
{
    public static string FilePath(string contentRoot, Guid draftId) =>
        Path.Combine(contentRoot, "App_Data", "comunicado-drafts", $"{draftId:N}.xlsx");

    public static async Task SaveAsync(string contentRoot, Guid draftId, byte[] bytes, CancellationToken ct)
    {
        var path = FilePath(contentRoot, draftId);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);
        await File.WriteAllBytesAsync(path, bytes, ct);
    }

    public static async Task<byte[]?> TryReadAsync(string contentRoot, Guid draftId, CancellationToken ct)
    {
        var path = FilePath(contentRoot, draftId);
        if (!File.Exists(path))
            return null;
        return await File.ReadAllBytesAsync(path, ct);
    }

    public static void Delete(string contentRoot, Guid draftId)
    {
        var path = FilePath(contentRoot, draftId);
        if (File.Exists(path))
            File.Delete(path);
    }
}
