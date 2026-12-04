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
    Task<(ImportReleaseEnqueueResult? Result, IReadOnlyList<string> Errors)> EnqueueReleaseAsync(
        Guid draftId,
        string releasedBy,
        bool allowDuplicateSourceHash,
        bool emailOnly,
        CancellationToken ct);
    Task<ComunicadosEspeciaisStampProgress?> GetStampProgressAsync(long loteId, CancellationToken ct);
}
