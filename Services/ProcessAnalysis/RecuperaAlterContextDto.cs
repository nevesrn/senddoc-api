namespace SendDoc.Api.Services.ProcessAnalysis;

public sealed record RecuperaAlterContextDto(
    string CatalogId,
    string ProcessName,
    string? ClassName,
    string? Method,
    string HandlerSource,
    string? SourceFile,
    string Summary,
    IReadOnlyList<string> Details,
    string? PipelineNote,
    string? SourceHint,
    string? MethodSourceExcerpt);
