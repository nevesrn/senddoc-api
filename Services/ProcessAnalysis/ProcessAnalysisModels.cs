namespace SendDoc.Api.Services.ProcessAnalysis;

public sealed record ProcessCatalogEntry(
    string Id,
    string System,
    string Name,
    string? Method,
    string? ClassName,
    string Summary,
    IReadOnlyList<string> Details,
    string? PipelineNote,
    string? SourceHint);

public sealed record ProcessAnalysisSearchResult(
    string Query,
    int Total,
    IReadOnlyList<ProcessCatalogEntry> Items);

public sealed record ProcessSystemInfo(string System, int Count);
