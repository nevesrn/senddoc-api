using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace SendDoc.Api.Services.ProcessAnalysis;

public sealed record RecuperaCatalogSyncItemDto(
    string CatalogId,
    string ProcessName,
    string? ClassName,
    string? Method,
    string Summary,
    IReadOnlyList<string> Details,
    string? PipelineNote,
    string? SourceHint,
    string? HandlerSource,
    string? SourceFile,
    string? MethodSourceExcerpt);

public sealed record RecuperaCatalogSyncRequest(
    IReadOnlyList<RecuperaCatalogSyncItemDto> Items,
    string? SyncedBy);

public sealed record RecuperaCatalogMetaDto(
    DateTime LastSyncUtc,
    int ItemCount,
    string SyncedBy);

public interface IRecuperaProcessCatalogStore
{
    Task<int> ReplaceAllAsync(IReadOnlyList<RecuperaCatalogSyncItemDto> items, string syncedBy, CancellationToken ct);
    Task<IReadOnlyList<ProcessCatalogEntry>> GetAllAsync(CancellationToken ct);
    Task<ProcessCatalogEntry?> GetByIdAsync(string catalogId, CancellationToken ct);
    Task<RecuperaCatalogMetaDto?> GetMetaAsync(CancellationToken ct);
    Task<bool> HasDataAsync(CancellationToken ct);
}

public sealed class RecuperaProcessCatalogStore : IRecuperaProcessCatalogStore
{
    private readonly string _connectionString;

    public RecuperaProcessCatalogStore(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("DefaultConnection nao configurada.");
    }

    public async Task<int> ReplaceAllAsync(
        IReadOnlyList<RecuperaCatalogSyncItemDto> items,
        string syncedBy,
        CancellationToken ct)
    {
        using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        using var tx = cn.BeginTransaction();

        await cn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM dbo.Recupera_ProcessCatalog",
            transaction: tx,
            cancellationToken: ct));

        const string insertSql = @"
INSERT INTO dbo.Recupera_ProcessCatalog
    (CatalogId, ProcessName, ClassName, MethodName, Summary, DetailsJson,
     PipelineNote, SourceHint, HandlerSource, SourceFile, MethodSourceExcerpt, UpdatedAtUtc)
VALUES
    (@CatalogId, @ProcessName, @ClassName, @MethodName, @Summary, @DetailsJson,
     @PipelineNote, @SourceHint, @HandlerSource, @SourceFile, @MethodSourceExcerpt, SYSUTCDATETIME())";

        foreach (var item in items)
        {
            await cn.ExecuteAsync(new CommandDefinition(insertSql, new
            {
                item.CatalogId,
                item.ProcessName,
                ClassName = item.ClassName,
                MethodName = item.Method,
                item.Summary,
                DetailsJson = JsonSerializer.Serialize(item.Details),
                item.PipelineNote,
                item.SourceHint,
                item.HandlerSource,
                item.SourceFile,
                item.MethodSourceExcerpt
            }, transaction: tx, cancellationToken: ct));
        }

        await cn.ExecuteAsync(new CommandDefinition(@"
MERGE dbo.Recupera_ProcessCatalogMeta AS t
USING (SELECT 1 AS Id) AS s ON t.Id = s.Id
WHEN MATCHED THEN UPDATE SET LastSyncUtc = SYSUTCDATETIME(), ItemCount = @ItemCount, SyncedBy = @SyncedBy
WHEN NOT MATCHED THEN INSERT (Id, LastSyncUtc, ItemCount, SyncedBy) VALUES (1, SYSUTCDATETIME(), @ItemCount, @SyncedBy);",
            new { ItemCount = items.Count, SyncedBy = syncedBy },
            transaction: tx,
            cancellationToken: ct));

        tx.Commit();
        return items.Count;
    }

    public async Task<IReadOnlyList<ProcessCatalogEntry>> GetAllAsync(CancellationToken ct)
    {
        using var cn = new SqlConnection(_connectionString);
        var rows = await cn.QueryAsync<CatalogRow>(new CommandDefinition(@"
SELECT CatalogId, ProcessName, ClassName, MethodName, Summary, DetailsJson,
       PipelineNote, SourceHint
FROM dbo.Recupera_ProcessCatalog
ORDER BY ProcessName",
            cancellationToken: ct));

        return rows.Select(MapRow).ToList();
    }

    public async Task<ProcessCatalogEntry?> GetByIdAsync(string catalogId, CancellationToken ct)
    {
        using var cn = new SqlConnection(_connectionString);
        var row = await cn.QueryFirstOrDefaultAsync<CatalogRow>(new CommandDefinition(@"
SELECT CatalogId, ProcessName, ClassName, MethodName, Summary, DetailsJson,
       PipelineNote, SourceHint
FROM dbo.Recupera_ProcessCatalog
WHERE CatalogId = @CatalogId",
            new { CatalogId = catalogId },
            cancellationToken: ct));

        return row is null ? null : MapRow(row);
    }

    public async Task<RecuperaCatalogMetaDto?> GetMetaAsync(CancellationToken ct)
    {
        using var cn = new SqlConnection(_connectionString);
        return await cn.QueryFirstOrDefaultAsync<RecuperaCatalogMetaDto>(new CommandDefinition(@"
SELECT LastSyncUtc, ItemCount, SyncedBy
FROM dbo.Recupera_ProcessCatalogMeta
WHERE Id = 1",
            cancellationToken: ct));
    }

    public async Task<bool> HasDataAsync(CancellationToken ct)
    {
        using var cn = new SqlConnection(_connectionString);
        var count = await cn.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT COUNT(1) FROM dbo.Recupera_ProcessCatalog",
            cancellationToken: ct));
        return count > 0;
    }

    internal async Task<RecuperaAlterContextDto?> GetAlterContextAsync(string catalogIdOrName, CancellationToken ct)
    {
        using var cn = new SqlConnection(_connectionString);
        var row = await cn.QueryFirstOrDefaultAsync<CatalogRow>(new CommandDefinition(@"
SELECT TOP 1 CatalogId, ProcessName, ClassName, MethodName, Summary, DetailsJson,
       PipelineNote, SourceHint, HandlerSource, SourceFile, MethodSourceExcerpt
FROM dbo.Recupera_ProcessCatalog
WHERE CatalogId = @Key OR ProcessName = @Key",
            new { Key = catalogIdOrName },
            cancellationToken: ct));

        if (row is null)
            return null;

        return new RecuperaAlterContextDto(
            row.CatalogId,
            row.ProcessName,
            row.ClassName,
            row.MethodName,
            row.HandlerSource ?? "Catalog",
            row.SourceFile,
            row.Summary,
            DeserializeDetails(row.DetailsJson),
            row.PipelineNote,
            row.SourceHint,
            row.MethodSourceExcerpt);
    }

    private static ProcessCatalogEntry MapRow(CatalogRow row)
        => new(
            row.CatalogId,
            "Recupera",
            row.ProcessName,
            row.MethodName,
            row.ClassName,
            row.Summary,
            DeserializeDetails(row.DetailsJson),
            row.PipelineNote,
            row.SourceHint);

    private static List<string> DeserializeDetails(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private sealed class CatalogRow
    {
        public string CatalogId { get; set; } = "";
        public string ProcessName { get; set; } = "";
        public string? ClassName { get; set; }
        public string? MethodName { get; set; }
        public string Summary { get; set; } = "";
        public string DetailsJson { get; set; } = "[]";
        public string? PipelineNote { get; set; }
        public string? SourceHint { get; set; }
        public string? HandlerSource { get; set; }
        public string? SourceFile { get; set; }
        public string? MethodSourceExcerpt { get; set; }
    }
}
