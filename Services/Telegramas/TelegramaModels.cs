using SendDoc.Api.Services.ComunicadosEspeciaisImport;

namespace SendDoc.Api.Services.Telegramas;

public sealed record TelegramaAvulsoRequest(
    Guid? TemplateId,
    string? HtmlBody,
    string? Subject,
    string? Nome,
    string Email,
    string? Email2,
    string? Email3,
    string? Whatsapp1,
    string? Whatsapp2,
    Dictionary<string, string>? Values);

public sealed record TelegramaSendResult(
    long LoteId,
    long RegistroId,
    Guid CartaId,
    string Codigo,
    string Status,
    string Message);

public sealed record TelegramaImportResult(
    Guid DraftId,
    string Tipo,
    string FileName,
    int RowCount,
    string Status);

public sealed record TelegramaReleaseResult(
    long LoteId,
    int Generated,
    string FileName,
    string Message);

public sealed record TelegramaListItem(
    long RegistroId,
    Guid? CartaId,
    string Codigo,
    string? NomeDestinatario,
    string? Email,
    string? Whatsapp1,
    string Status,
    string? Origem,
    string? FileName,
    DateTime CreatedAt,
    string? ConsentStatus,
    string? FilaStatus,
    DateTime? FilaSentAt,
    string? FilaError);

public interface ITelegramaTemplateService
{
    Task<IReadOnlyList<ComunicadoEspecialTemplateListItemDto>> ListAsync(string? tipo, CancellationToken ct);
    Task<ComunicadoEspecialTemplateDto?> GetAsync(Guid templateId, CancellationToken ct);
    Task<ComunicadoEspecialTemplateDto> CreateAsync(ComunicadoEspecialTemplateSaveRequest request, string user, CancellationToken ct);
    Task<ComunicadoEspecialTemplateDto?> UpdateAsync(Guid templateId, ComunicadoEspecialTemplateSaveRequest request, string user, CancellationToken ct);
    Task<bool> ActivateAsync(Guid templateId, string user, CancellationToken ct);
    Task<bool> DeleteAsync(Guid templateId, CancellationToken ct);
    Task<ComunicadoEspecialTemplatePreviewResponse> PreviewAsync(ComunicadoEspecialTemplatePreviewRequest request, CancellationToken ct);
    Task<ComunicadoEspecialTemplatePreviewResponse> PreviewFromXlsxAsync(Guid templateId, byte[] fileBytes, int rowIndex, CancellationToken ct);
    IReadOnlyList<ComunicadoEspecialTemplateVariableDto> VariablesFromXlsxHeaders(byte[] fileBytes);
}
