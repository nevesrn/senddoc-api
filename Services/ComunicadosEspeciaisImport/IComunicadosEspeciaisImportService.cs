namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

public interface IComunicadosEspeciaisImportService
{
    Task<(ImportUploadResult? Result, IReadOnlyList<string> Errors)> UploadAndValidateAsync(
        string tipo,
        string fileName,
        byte[] fileBytes,
        string importedBy,
        CancellationToken ct);

    Task<ImportDraftDto?> GetDraftAsync(Guid draftId, CancellationToken ct);
    Task<bool> CancelDraftAsync(Guid draftId, CancellationToken ct);
    Task<byte[]?> GeneratePreviewPdfAsync(Guid draftId, CancellationToken ct);
    Task<(ImportReleaseResult? Result, IReadOnlyList<string> Errors)> ReleaseDraftAsync(
        Guid draftId,
        string releasedBy,
        bool allowDuplicateSourceHash,
        CancellationToken ct);
}
