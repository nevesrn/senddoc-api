namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

public sealed record SheetRow(int RowNumber, IReadOnlyList<string> Values, IReadOnlyDictionary<string, string> ValuesByHeader);

public sealed record ImportDraftDto(
    Guid DraftId,
    string Tipo,
    string FileName,
    string Status,
    int TotalRows,
    string ImportedBy,
    DateTime ImportedAt);

public sealed record ImportUploadResult(ImportDraftDto Draft);

public sealed record ImportReleaseResult(long LoteId, int RegistrosGerados, string FileName, string Message);

public sealed record ImportValidationResult(
    bool IsValid,
    IReadOnlyList<string> Errors,
    IReadOnlyList<SheetRow> Rows,
    IReadOnlyList<string> HeaderKeys);
