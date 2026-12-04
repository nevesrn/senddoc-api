namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

public sealed record ComunicadoEspecialTemplateVariableDto(
    int? VariableId,
    string Placeholder,
    string Source,
    string? ColumnName,
    string? ConfigKey,
    string? ComputedKey,
    string? DefaultValue,
    bool Required,
    int SortOrder);

public sealed record ComunicadoEspecialTemplateDto(
    Guid TemplateId,
    string Nome,
    string Tipo,
    string HtmlBody,
    string? Subject,
    bool IsActive,
    bool UsaTimestamp,
    int Version,
    string? LegacyFileName,
    string CreatedBy,
    DateTime CreatedAt,
    string? UpdatedBy,
    DateTime? UpdatedAt,
    IReadOnlyList<string> Placeholders,
    IReadOnlyList<ComunicadoEspecialTemplateVariableDto> Variables);

public sealed record ComunicadoEspecialActiveTemplateDto(
    Guid TemplateId,
    string Tipo,
    string HtmlBody,
    string? Subject,
    int Version,
    bool UsaTimestamp,
    IReadOnlyList<ComunicadoEspecialTemplateVariableDto> Variables);

public sealed record ComunicadoEspecialTemplateListItemDto(
    Guid TemplateId,
    string Nome,
    string Tipo,
    string? Subject,
    bool IsActive,
    bool UsaTimestamp,
    int Version,
    string? UpdatedBy,
    DateTime? UpdatedAt);

public sealed record ComunicadoEspecialTemplateSaveRequest(
    string Nome,
    string Tipo,
    string HtmlBody,
    string? Subject,
    bool Activate,
    bool? UsaTimestamp,
    IReadOnlyList<ComunicadoEspecialTemplateVariableDto>? Variables);

public sealed record ComunicadoEspecialTemplatePreviewRequest(
    Guid? TemplateId,
    string? HtmlBody,
    string Tipo,
    Dictionary<string, string>? Values,
    int? RowIndex,
    IReadOnlyList<ComunicadoEspecialTemplateVariableDto>? Variables);

public sealed record ComunicadoEspecialTemplatePreviewResponse(
    string Html,
    IReadOnlyList<string> Placeholders,
    IReadOnlyDictionary<string, string> ValuesUsed);

public interface IComunicadosEspeciaisTemplateService
{
    Task EnsureSeededAsync(CancellationToken ct);
    Task<IReadOnlyList<ComunicadoEspecialTemplateListItemDto>> ListAsync(string? tipo, CancellationToken ct);
    Task<ComunicadoEspecialTemplateDto?> GetAsync(Guid templateId, CancellationToken ct);
    Task<ComunicadoEspecialActiveTemplateDto?> GetActiveAsync(string tipo, CancellationToken ct);
    Task<ComunicadoEspecialTemplateDto> CreateAsync(ComunicadoEspecialTemplateSaveRequest request, string user, CancellationToken ct);
    Task<ComunicadoEspecialTemplateDto?> UpdateAsync(Guid templateId, ComunicadoEspecialTemplateSaveRequest request, string user, CancellationToken ct);
    Task<bool> ActivateAsync(Guid templateId, string user, CancellationToken ct);
    Task<bool> DeleteAsync(Guid templateId, CancellationToken ct);
    Task<string> GetActiveHtmlAsync(string tipo, CancellationToken ct);
    Task<ComunicadoEspecialTemplatePreviewResponse> PreviewAsync(ComunicadoEspecialTemplatePreviewRequest request, CancellationToken ct);
    Task<ComunicadoEspecialTemplatePreviewResponse> PreviewFromXlsxAsync(Guid templateId, byte[] fileBytes, int rowIndex, CancellationToken ct);
    IReadOnlyList<ComunicadoEspecialTemplateVariableDto> GetDefaultVariables(string tipo);
    IReadOnlyList<string> GetDefaultPlaceholders(string tipo);
    IReadOnlyList<ComunicadoEspecialTemplateVariableDto> VariablesFromXlsxHeaders(byte[] fileBytes);
}
