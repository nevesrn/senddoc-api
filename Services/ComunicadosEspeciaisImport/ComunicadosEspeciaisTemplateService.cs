using System.Data.Common;
using System.Globalization;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

public sealed class ComunicadosEspeciaisTemplateService : IComunicadosEspeciaisTemplateService
{
    private const string ResourceSubPath = "Resources/ComunicadosEspeciais";

    private static readonly IReadOnlyDictionary<string, (string FileName, string Nome, string? Subject)> SeedTemplates =
        new Dictionary<string, (string, string, string?)>(StringComparer.OrdinalIgnoreCase)
        {
            ["INADIMPLENCIA"] = ("HAPVIDA_NDISP_CARTA INAD_PJ.html", "Carta Inadimplencia PJ", null),
            ["IMOTIVADO"] = ("HAP_COM_RECISAO_CONTRATO_NOVO.html", "Carta Rescisao Imotivada", null),
            ["COMUNICADO"] = ("Comunicado_hapvida_Notificacao de atualizacao de cadastro.html", "Comunicado Atualizacao Cadastro", null)
        };

    private readonly string _connectionString;
    private readonly string _resourcePath;
    private readonly string _webRoot;
    private readonly ComunicadosEspeciaisNdiSpOptions _ndi;

    public ComunicadosEspeciaisTemplateService(IConfiguration configuration, IWebHostEnvironment env)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection nao configurada.");
        _resourcePath = Path.Combine(env.ContentRootPath, ResourceSubPath);
        _webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
        _ndi = ComunicadosEspeciaisNdiSpOptions.From(configuration.GetSection("NdiSp"));
    }

    public async Task EnsureSeededAsync(CancellationToken ct)
    {
        await using var cn = new SqlConnection(_connectionString);
        var count = await cn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(1) FROM dbo.ComunicadoEspecial_Template;",
            cancellationToken: ct));
        if (count > 0)
        {
            await EnsureVariablesSeededAsync(ct);
            return;
        }

        foreach (var (tipo, seed) in SeedTemplates)
        {
            var html = ComunicadosEspeciaisTemplateHtml.ReadLegacyFile(_resourcePath, seed.FileName);
            var id = Guid.NewGuid();
            await cn.ExecuteAsync(new CommandDefinition(@"
INSERT INTO dbo.ComunicadoEspecial_Template
    (TemplateId, Nome, Tipo, HtmlBody, Subject, IsActive, Version, LegacyFileName, CreatedBy)
VALUES
    (@TemplateId, @Nome, @Tipo, @HtmlBody, @Subject, 1, 1, @LegacyFileName, 'seed');",
                new
                {
                    TemplateId = id,
                    seed.Nome,
                    Tipo = tipo,
                    HtmlBody = html,
                    Subject = seed.Subject,
                    LegacyFileName = seed.FileName
                },
                cancellationToken: ct));

            await InsertVariablesAsync(cn, null, id, ComunicadosEspeciaisTemplateVariableDefaults.LegacyForTipo(tipo), ct);
        }
    }

    public async Task<IReadOnlyList<ComunicadoEspecialTemplateListItemDto>> ListAsync(string? tipo, CancellationToken ct)
    {
        await EnsureSeededAsync(ct);
        await using var cn = new SqlConnection(_connectionString);
        var normalizedFilter = string.IsNullOrWhiteSpace(tipo)
            ? null
            : ComunicadosEspeciaisTemplateApelido.NormalizeApelido(tipo)
                ?? ComunicadosEspeciaisImportValidator.NormalizeTipo(tipo);

        var usaTimestampSelect = await TimestampSelectSqlAsync(cn, ct);
        var rows = await cn.QueryAsync<ComunicadoEspecialTemplateListItemDto>(new CommandDefinition($@"
SELECT TemplateId, Nome, Tipo, Subject, IsActive, {usaTimestampSelect}, Version, UpdatedBy, UpdatedAt
FROM dbo.ComunicadoEspecial_Template
WHERE (@Tipo IS NULL OR Tipo = @Tipo)
ORDER BY Tipo, IsActive DESC, UpdatedAt DESC, CreatedAt DESC;",
            new { Tipo = normalizedFilter },
            cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<ComunicadoEspecialTemplateDto?> GetAsync(Guid templateId, CancellationToken ct)
    {
        await EnsureSeededAsync(ct);
        await using var cn = new SqlConnection(_connectionString);
        var usaTimestampSelect = await TimestampSelectSqlAsync(cn, ct);
        var row = await cn.QueryFirstOrDefaultAsync<TemplateRow>(new CommandDefinition($@"
SELECT TemplateId, Nome, Tipo, HtmlBody, Subject, IsActive, {usaTimestampSelect}, Version, LegacyFileName,
       CreatedBy, CreatedAt, UpdatedBy, UpdatedAt
FROM dbo.ComunicadoEspecial_Template
WHERE TemplateId = @TemplateId;",
            new { TemplateId = templateId },
            cancellationToken: ct));

        if (row is null)
            return null;

        var variables = await LoadVariablesAsync(cn, null, templateId, ct);
        return ToDto(row, variables);
    }

    public async Task<ComunicadoEspecialActiveTemplateDto?> GetActiveAsync(string tipo, CancellationToken ct)
    {
        var apelido = ResolveApelidoOrThrow(tipo);
        await EnsureSeededAsync(ct);

        await using var cn = new SqlConnection(_connectionString);
        var usaTimestampSelect = await TimestampSelectSqlAsync(cn, ct);
        var row = await cn.QueryFirstOrDefaultAsync<TemplateRow>(new CommandDefinition($@"
SELECT TOP (1) TemplateId, Nome, Tipo, HtmlBody, Subject, IsActive, {usaTimestampSelect}, Version, LegacyFileName,
       CreatedBy, CreatedAt, UpdatedBy, UpdatedAt
FROM dbo.ComunicadoEspecial_Template
WHERE Tipo = @Tipo AND IsActive = 1
ORDER BY UpdatedAt DESC, CreatedAt DESC;",
            new { Tipo = apelido },
            cancellationToken: ct));

        if (row is null)
        {
            if (!SeedTemplates.TryGetValue(apelido, out var seed))
                return null;

            return new ComunicadoEspecialActiveTemplateDto(
                Guid.Empty,
                apelido,
                ComunicadosEspeciaisTemplateHtml.ReadLegacyFile(_resourcePath, seed.FileName),
                seed.Subject,
                1,
                true,
                ComunicadosEspeciaisTemplateVariableDefaults.LegacyForTipo(apelido));
        }

        var variables = await LoadVariablesAsync(cn, null, row.TemplateId, ct);
        if (variables.Count == 0)
        {
            variables = string.IsNullOrWhiteSpace(row.LegacyFileName)
                ? Array.Empty<ComunicadoEspecialTemplateVariableDto>()
                : ComunicadosEspeciaisTemplateVariableDefaults.LegacyForTipo(apelido);
        }

        return new ComunicadoEspecialActiveTemplateDto(
            row.TemplateId, row.Tipo, row.HtmlBody, row.Subject, row.Version, row.UsaTimestamp, variables);
    }

    public async Task<ComunicadoEspecialTemplateDto> CreateAsync(
        ComunicadoEspecialTemplateSaveRequest request,
        string user,
        CancellationToken ct)
    {
        var apelido = ComunicadosEspeciaisTemplateApelido.NormalizeApelidoOrThrow(request.Tipo, rejectLegacyForNewTemplate: true);
        ValidateSaveRequest(request, apelido, isLegacy: false);

        var id = Guid.NewGuid();
        var variables = NormalizeVariables(request.Variables, apelido);
        var usaTimestamp = request.UsaTimestamp ?? true;

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = await cn.BeginTransactionAsync(ct);
        var hasUsaTimestamp = await HasUsaTimestampColumnAsync(cn, ct, (SqlTransaction)tx);
        if (!hasUsaTimestamp && request.UsaTimestamp == false)
            throw new InvalidOperationException(
                "Para desligar o carimbo, execute sql/2026-09-11_comunicadoespecial_template_usa_timestamp.sql e recarregue a API.");

        if (request.Activate)
        {
            await cn.ExecuteAsync(new CommandDefinition(
                "UPDATE dbo.ComunicadoEspecial_Template SET IsActive = 0 WHERE Tipo = @Tipo AND IsActive = 1;",
                new { Tipo = apelido },
                transaction: tx,
                cancellationToken: ct));
        }

        await cn.ExecuteAsync(new CommandDefinition($@"
INSERT INTO dbo.ComunicadoEspecial_Template
    (TemplateId, Nome, Tipo, HtmlBody, Subject, IsActive{(hasUsaTimestamp ? ", UsaTimestamp" : "")}, Version, CreatedBy, UpdatedAt, UpdatedBy)
VALUES
    (@TemplateId, @Nome, @Tipo, @HtmlBody, @Subject, @IsActive{(hasUsaTimestamp ? ", @UsaTimestamp" : "")}, 1, @CreatedBy, SYSUTCDATETIME(), @CreatedBy);",
            new
            {
                TemplateId = id,
                Nome = request.Nome.Trim(),
                Tipo = apelido,
                HtmlBody = request.HtmlBody,
                Subject = string.IsNullOrWhiteSpace(request.Subject) ? null : request.Subject.Trim(),
                IsActive = request.Activate,
                UsaTimestamp = usaTimestamp,
                CreatedBy = user
            },
            transaction: tx,
            cancellationToken: ct));

        await InsertVariablesAsync(cn, tx, id, variables, ct);
        await tx.CommitAsync(ct);
        return (await GetAsync(id, ct))!;
    }

    public async Task<ComunicadoEspecialTemplateDto?> UpdateAsync(
        Guid templateId,
        ComunicadoEspecialTemplateSaveRequest request,
        string user,
        CancellationToken ct)
    {
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = await cn.BeginTransactionAsync(ct);

        var usaTimestampSelect = await TimestampSelectSqlAsync(cn, ct, (SqlTransaction)tx);
        var current = await cn.QueryFirstOrDefaultAsync<TemplateRow>(new CommandDefinition($@"
SELECT TemplateId, Nome, Tipo, HtmlBody, Subject, IsActive, {usaTimestampSelect}, Version, LegacyFileName,
       CreatedBy, CreatedAt, UpdatedBy, UpdatedAt
FROM dbo.ComunicadoEspecial_Template
WHERE TemplateId = @TemplateId;",
            new { TemplateId = templateId },
            transaction: tx,
            cancellationToken: ct));

        if (current is null)
            return null;

        var apelido = current.Tipo;
        var isLegacy = ComunicadosEspeciaisTemplateApelido.IsLegacyImportTipo(apelido);
        ValidateSaveRequest(request, apelido, isLegacy);

        var variables = NormalizeVariables(request.Variables, apelido);
        var usaTimestamp = request.UsaTimestamp ?? true;
        var hasUsaTimestamp = await HasUsaTimestampColumnAsync(cn, ct, (SqlTransaction)tx);
        if (!hasUsaTimestamp && request.UsaTimestamp == false)
            throw new InvalidOperationException(
                "Para desligar o carimbo, execute sql/2026-09-11_comunicadoespecial_template_usa_timestamp.sql e recarregue a API.");
        var subjectValue = isLegacy
            ? current.Subject
            : string.IsNullOrWhiteSpace(request.Subject) ? null : request.Subject.Trim();

        if (request.Activate)
        {
            await cn.ExecuteAsync(new CommandDefinition(
                "UPDATE dbo.ComunicadoEspecial_Template SET IsActive = 0 WHERE Tipo = @Tipo AND TemplateId <> @TemplateId;",
                new { Tipo = apelido, TemplateId = templateId },
                transaction: tx,
                cancellationToken: ct));
        }

        await cn.ExecuteAsync(new CommandDefinition($@"
UPDATE dbo.ComunicadoEspecial_Template
SET Nome = @Nome,
    HtmlBody = @HtmlBody,
    Subject = @Subject,
    IsActive = CASE WHEN @Activate = 1 THEN 1 ELSE IsActive END,
    {(hasUsaTimestamp ? "UsaTimestamp = @UsaTimestamp," : "")}
    Version = Version + 1,
    UpdatedBy = @UpdatedBy,
    UpdatedAt = SYSUTCDATETIME()
WHERE TemplateId = @TemplateId;",
            new
            {
                TemplateId = templateId,
                Nome = request.Nome.Trim(),
                HtmlBody = request.HtmlBody,
                Subject = subjectValue,
                Activate = request.Activate ? 1 : 0,
                UsaTimestamp = usaTimestamp,
                UpdatedBy = user
            },
            transaction: tx,
            cancellationToken: ct));

        await cn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM dbo.ComunicadoEspecial_TemplateVariable WHERE TemplateId = @TemplateId;",
            new { TemplateId = templateId },
            transaction: tx,
            cancellationToken: ct));

        await InsertVariablesAsync(cn, tx, templateId, variables, ct);
        await tx.CommitAsync(ct);
        return await GetAsync(templateId, ct);
    }

    public async Task<bool> ActivateAsync(Guid templateId, string user, CancellationToken ct)
    {
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = await cn.BeginTransactionAsync(ct);

        var tipoValue = await cn.QueryFirstOrDefaultAsync<string?>(new CommandDefinition(
            "SELECT Tipo FROM dbo.ComunicadoEspecial_Template WHERE TemplateId = @TemplateId;",
            new { TemplateId = templateId },
            transaction: tx,
            cancellationToken: ct));

        if (string.IsNullOrWhiteSpace(tipoValue))
            return false;

        await cn.ExecuteAsync(new CommandDefinition(
            "UPDATE dbo.ComunicadoEspecial_Template SET IsActive = 0 WHERE Tipo = @Tipo;",
            new { Tipo = tipoValue },
            transaction: tx,
            cancellationToken: ct));

        var affected = await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_Template
SET IsActive = 1, UpdatedBy = @UpdatedBy, UpdatedAt = SYSUTCDATETIME()
WHERE TemplateId = @TemplateId;",
            new { TemplateId = templateId, UpdatedBy = user },
            transaction: tx,
            cancellationToken: ct));

        await tx.CommitAsync(ct);
        return affected > 0;
    }

    public async Task<bool> DeleteAsync(Guid templateId, CancellationToken ct)
    {
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = await cn.BeginTransactionAsync(ct);

        var row = await cn.QueryFirstOrDefaultAsync<TemplateRow>(new CommandDefinition(
            "SELECT TemplateId, Tipo FROM dbo.ComunicadoEspecial_Template WHERE TemplateId = @TemplateId;",
            new { TemplateId = templateId },
            transaction: tx,
            cancellationToken: ct));

        if (row is null)
            return false;

        if (ComunicadosEspeciaisTemplateApelido.IsLegacyImportTipo(row.Tipo))
            throw new InvalidOperationException("Templates legados (INADIMPLENCIA, IMOTIVADO, COMUNICADO) nao podem ser excluidos.");

        await cn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM dbo.ComunicadoEspecial_TemplateVariable WHERE TemplateId = @TemplateId;",
            new { TemplateId = templateId },
            transaction: tx,
            cancellationToken: ct));

        var affected = await cn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM dbo.ComunicadoEspecial_Template WHERE TemplateId = @TemplateId;",
            new { TemplateId = templateId },
            transaction: tx,
            cancellationToken: ct));

        await tx.CommitAsync(ct);
        return affected > 0;
    }

    public async Task<string> GetActiveHtmlAsync(string tipo, CancellationToken ct)
    {
        var active = await GetActiveAsync(tipo, ct)
            ?? throw new InvalidOperationException("Tipo sem template ativo: " + tipo);
        return active.HtmlBody;
    }

    public async Task<ComunicadoEspecialTemplatePreviewResponse> PreviewAsync(
        ComunicadoEspecialTemplatePreviewRequest request,
        CancellationToken ct)
    {
        var apelido = ResolveApelidoOrThrow(request.Tipo);
        string htmlBody;
        IReadOnlyList<ComunicadoEspecialTemplateVariableDto> variables;

        if (!string.IsNullOrWhiteSpace(request.HtmlBody))
        {
            htmlBody = request.HtmlBody;
            variables = request.Variables ?? Array.Empty<ComunicadoEspecialTemplateVariableDto>();
        }
        else if (request.TemplateId.HasValue)
        {
            var tpl = await GetAsync(request.TemplateId.Value, ct)
                ?? throw new InvalidOperationException("Template nao encontrado.");
            htmlBody = tpl.HtmlBody;
            variables = request.Variables ?? tpl.Variables;
        }
        else
        {
            var active = await GetActiveAsync(apelido, ct);
            htmlBody = active?.HtmlBody ?? "";
            variables = request.Variables ?? active?.Variables ?? Array.Empty<ComunicadoEspecialTemplateVariableDto>();
        }

        var values = request.Values is { Count: > 0 }
            ? new Dictionary<string, string>(request.Values, StringComparer.OrdinalIgnoreCase)
            : ComunicadosEspeciaisVariableResolver.ResolveSample(apelido, variables, _ndi);

        var rendered = ComunicadosEspeciaisTemplateHtml.Render(htmlBody, values);
        rendered = await ComunicadosEspeciaisHtmlImageInliner.PrepareHtmlForPreviewAsync(rendered, _webRoot, ct);
        return new ComunicadoEspecialTemplatePreviewResponse(
            rendered,
            ComunicadosEspeciaisTemplateHtml.ExtractPlaceholders(htmlBody),
            values);
    }

    public async Task<ComunicadoEspecialTemplatePreviewResponse> PreviewFromXlsxAsync(
        Guid templateId,
        byte[] fileBytes,
        int rowIndex,
        CancellationToken ct)
    {
        var tpl = await GetAsync(templateId, ct)
            ?? throw new InvalidOperationException("Template nao encontrado.");

        var rows = ComunicadosEspeciaisXlsxReader.ReadSheet(
            fileBytes,
            ComunicadosEspeciaisImportValidator.SheetReadKey(tpl.Tipo));
        if (rows.Count == 0)
            throw new InvalidOperationException("Planilha sem linhas de dados.");

        var idx = Math.Clamp(rowIndex, 0, rows.Count - 1);
        var variables = tpl.Variables.Count > 0
            ? tpl.Variables
            : string.IsNullOrWhiteSpace(tpl.LegacyFileName)
                ? Array.Empty<ComunicadoEspecialTemplateVariableDto>()
                : ComunicadosEspeciaisTemplateVariableDefaults.LegacyForTipo(tpl.Tipo);

        var options = new ComunicadosEspeciaisVariableResolveOptions { PreviewMode = true };
        if (tpl.Tipo.Equals("INADIMPLENCIA", StringComparison.OrdinalIgnoreCase))
        {
            var group = ComunicadosEspeciaisInadimplenciaGrouping.FindGroupForRowIndex(rows, idx);
            var tabela = group is { Count: > 0 }
                ? ComunicadosEspeciaisInadimplenciaGrouping.BuildTabelaHtml(group)
                : ComunicadosEspeciaisInadimplenciaGrouping.BuildTabelaHtml(new[]
                {
                    ComunicadosEspeciaisInadimplenciaGrouping.Extract(rows[idx])
                });
            options = new ComunicadosEspeciaisVariableResolveOptions
            {
                PreviewMode = true,
                TabelaHtmlOverride = tabela
            };
        }

        var values = ComunicadosEspeciaisVariableResolver.Resolve(
            variables,
            rows[idx],
            _ndi,
            options);

        var rendered = ComunicadosEspeciaisTemplateHtml.Render(tpl.HtmlBody, values);
        rendered = await ComunicadosEspeciaisHtmlImageInliner.PrepareHtmlForPreviewAsync(rendered, _webRoot, ct);
        return new ComunicadoEspecialTemplatePreviewResponse(
            rendered,
            ComunicadosEspeciaisTemplateHtml.ExtractPlaceholders(tpl.HtmlBody),
            values);
    }

    public IReadOnlyList<ComunicadoEspecialTemplateVariableDto> GetDefaultVariables(string tipo)
    {
        var apelido = ResolveApelidoOrThrow(tipo);
        if (ComunicadosEspeciaisTemplateApelido.IsLegacyImportTipo(apelido))
            return ComunicadosEspeciaisTemplateVariableDefaults.LegacyForTipo(apelido);
        return Array.Empty<ComunicadoEspecialTemplateVariableDto>();
    }

    public IReadOnlyList<string> GetDefaultPlaceholders(string tipo) =>
        GetDefaultVariables(tipo).Select(v => v.Placeholder).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public IReadOnlyList<ComunicadoEspecialTemplateVariableDto> VariablesFromXlsxHeaders(byte[] fileBytes)
    {
        var headers = ComunicadosEspeciaisXlsxReader.ReadHeaderKeys(fileBytes, "GENERIC");
        if (headers.Count == 0)
            throw new InvalidOperationException("Planilha sem cabecalho na primeira linha.");

        var contactSet = new HashSet<string>(
            ComunicadosEspeciaisSpreadsheetSchema.ContactColumns,
            StringComparer.OrdinalIgnoreCase);

        var list = new List<ComunicadoEspecialTemplateVariableDto>();
        var order = 1;
        foreach (var header in headers)
        {
            if (string.IsNullOrWhiteSpace(header) || contactSet.Contains(header))
                continue;

            list.Add(new ComunicadoEspecialTemplateVariableDto(
                null,
                ComunicadosEspeciaisSpreadsheetSchema.PlaceholderFromColumn(header),
                "column",
                header,
                null,
                null,
                null,
                false,
                order++));
        }

        if (list.Count == 0)
            throw new InvalidOperationException("Nenhuma coluna de dados encontrada (excluindo e-mail e endereco).");

        return list;
    }

    private async Task EnsureVariablesSeededAsync(CancellationToken ct)
    {
        if (!await TableExistsAsync("ComunicadoEspecial_TemplateVariable", ct))
            return;

        await using var cn = new SqlConnection(_connectionString);
        var templates = await cn.QueryAsync<(Guid TemplateId, string Tipo)>(new CommandDefinition(@"
SELECT t.TemplateId, t.Tipo
FROM dbo.ComunicadoEspecial_Template t
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.ComunicadoEspecial_TemplateVariable v WHERE v.TemplateId = t.TemplateId
);",
            cancellationToken: ct));

        foreach (var (templateId, tipo) in templates)
        {
            if (!ComunicadosEspeciaisTemplateApelido.IsLegacyImportTipo(tipo))
                continue;
            await InsertVariablesAsync(cn, null, templateId, ComunicadosEspeciaisTemplateVariableDefaults.LegacyForTipo(tipo), ct);
        }

        await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE v
   SET Source = 'column',
       ColumnName = 'OPERADORA',
       ConfigKey = NULL
  FROM dbo.ComunicadoEspecial_TemplateVariable v
 INNER JOIN dbo.ComunicadoEspecial_Template t ON t.TemplateId = v.TemplateId
 WHERE LOWER(LTRIM(RTRIM(v.Placeholder))) = 'operadora'
   AND LOWER(LTRIM(RTRIM(v.Source))) = 'config'
   AND UPPER(LTRIM(RTRIM(ISNULL(v.ConfigKey, '')))) = 'NOMEOPERADORA'
   AND t.Tipo IN ('INADIMPLENCIA', 'IMOTIVADO');",
            cancellationToken: ct));

        await cn.ExecuteAsync(new CommandDefinition(@"
INSERT INTO dbo.ComunicadoEspecial_TemplateVariable
    (TemplateId, Placeholder, Source, ColumnName, ConfigKey, ComputedKey, DefaultValue, Required, SortOrder)
SELECT t.TemplateId, 'CONTRATO', 'column', 'CONTRATO', NULL, NULL, NULL, 0, 3
FROM dbo.ComunicadoEspecial_Template t
WHERE t.Tipo = 'INADIMPLENCIA'
  AND NOT EXISTS (
      SELECT 1
        FROM dbo.ComunicadoEspecial_TemplateVariable v
       WHERE v.TemplateId = t.TemplateId
         AND LOWER(LTRIM(RTRIM(v.Placeholder))) = 'contrato'
  );",
            cancellationToken: ct));
    }

    private static async Task<bool> HasUsaTimestampColumnAsync(
        SqlConnection cn,
        CancellationToken ct,
        SqlTransaction? tx = null)
    {
        var length = await cn.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT COL_LENGTH('dbo.ComunicadoEspecial_Template', 'UsaTimestamp');",
            transaction: tx,
            cancellationToken: ct));
        return length is > 0;
    }

    private static async Task<string> TimestampSelectSqlAsync(
        SqlConnection cn,
        CancellationToken ct,
        SqlTransaction? tx = null) =>
        await HasUsaTimestampColumnAsync(cn, ct, tx)
            ? "ISNULL(UsaTimestamp, 1) AS UsaTimestamp"
            : "CAST(1 AS bit) AS UsaTimestamp";

    private async Task<bool> TableExistsAsync(string tableName, CancellationToken ct)
    {
        await using var cn = new SqlConnection(_connectionString);
        var count = await cn.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT OBJECT_ID(@TableName, 'U');",
            new { TableName = "dbo." + tableName },
            cancellationToken: ct));
        return count.HasValue && count.Value > 0;
    }

    private static async Task<IReadOnlyList<ComunicadoEspecialTemplateVariableDto>> LoadVariablesAsync(
        SqlConnection cn,
        SqlTransaction? tx,
        Guid templateId,
        CancellationToken ct)
    {
        try
        {
            var rows = await cn.QueryAsync<VariableRow>(new CommandDefinition(@"
SELECT VariableId, Placeholder, Source, ColumnName, ConfigKey, ComputedKey, DefaultValue, Required, SortOrder
FROM dbo.ComunicadoEspecial_TemplateVariable
WHERE TemplateId = @TemplateId
ORDER BY SortOrder, VariableId;",
                new { TemplateId = templateId },
                transaction: tx,
                cancellationToken: ct));

            return rows.Select(r => new ComunicadoEspecialTemplateVariableDto(
                r.VariableId,
                r.Placeholder,
                r.Source,
                r.ColumnName,
                r.ConfigKey,
                r.ComputedKey,
                r.DefaultValue,
                r.Required,
                r.SortOrder)).ToList();
        }
        catch (SqlException ex) when (ex.Number is 208)
        {
            return Array.Empty<ComunicadoEspecialTemplateVariableDto>();
        }
    }

    private static async Task InsertVariablesAsync(
        SqlConnection cn,
        DbTransaction? tx,
        Guid templateId,
        IReadOnlyList<ComunicadoEspecialTemplateVariableDto> variables,
        CancellationToken ct)
    {
        if (variables.Count == 0)
            return;

        foreach (var variable in variables.OrderBy(v => v.SortOrder))
        {
            await cn.ExecuteAsync(new CommandDefinition(@"
INSERT INTO dbo.ComunicadoEspecial_TemplateVariable
    (TemplateId, Placeholder, Source, ColumnName, ConfigKey, ComputedKey, DefaultValue, Required, SortOrder)
VALUES
    (@TemplateId, @Placeholder, @Source, @ColumnName, @ConfigKey, @ComputedKey, @DefaultValue, @Required, @SortOrder);",
                new
                {
                    TemplateId = templateId,
                    Placeholder = variable.Placeholder.Trim(),
                    Source = variable.Source.Trim().ToLowerInvariant(),
                    ColumnName = string.IsNullOrWhiteSpace(variable.ColumnName) ? null : variable.ColumnName.Trim(),
                    ConfigKey = string.IsNullOrWhiteSpace(variable.ConfigKey) ? null : variable.ConfigKey.Trim(),
                    ComputedKey = string.IsNullOrWhiteSpace(variable.ComputedKey) ? null : variable.ComputedKey.Trim(),
                    DefaultValue = string.IsNullOrWhiteSpace(variable.DefaultValue) ? null : variable.DefaultValue.Trim(),
                    variable.Required,
                    variable.SortOrder
                },
                transaction: tx,
                cancellationToken: ct));
        }
    }

    private static IReadOnlyList<ComunicadoEspecialTemplateVariableDto> NormalizeVariables(
        IReadOnlyList<ComunicadoEspecialTemplateVariableDto>? variables,
        string apelido)
    {
        if (variables is null or { Count: 0 })
            return Array.Empty<ComunicadoEspecialTemplateVariableDto>();

        return variables
            .Where(v => !string.IsNullOrWhiteSpace(v.Placeholder))
            .Select((v, idx) => new ComunicadoEspecialTemplateVariableDto(
                v.VariableId,
                v.Placeholder.Trim(),
                v.Source.Trim().ToLowerInvariant(),
                string.IsNullOrWhiteSpace(v.ColumnName) ? null : v.ColumnName.Trim(),
                string.IsNullOrWhiteSpace(v.ConfigKey) ? null : v.ConfigKey.Trim(),
                string.IsNullOrWhiteSpace(v.ComputedKey) ? null : v.ComputedKey.Trim(),
                string.IsNullOrWhiteSpace(v.DefaultValue) ? null : v.DefaultValue.Trim(),
                v.Required,
                v.SortOrder > 0 ? v.SortOrder : idx + 1))
            .ToList();
    }

    private static ComunicadoEspecialTemplateDto ToDto(
        TemplateRow row,
        IReadOnlyList<ComunicadoEspecialTemplateVariableDto> variables)
    {
        var placeholders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in ComunicadosEspeciaisTemplateHtml.ExtractPlaceholders(row.HtmlBody))
            placeholders.Add(key);
        if (!string.IsNullOrWhiteSpace(row.Subject))
        {
            foreach (var key in ComunicadosEspeciaisTemplateHtml.ExtractPlaceholders(row.Subject))
                placeholders.Add(key);
        }

        return new(
            row.TemplateId,
            row.Nome,
            row.Tipo,
            row.HtmlBody,
            row.Subject,
            row.IsActive,
            row.UsaTimestamp,
            row.Version,
            row.LegacyFileName,
            row.CreatedBy,
            row.CreatedAt,
            row.UpdatedBy,
            row.UpdatedAt,
            placeholders.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            variables);
    }

    private static string ResolveApelidoOrThrow(string raw)
    {
        var apelido = ComunicadosEspeciaisTemplateApelido.NormalizeApelido(raw)
            ?? ComunicadosEspeciaisImportValidator.NormalizeTipo(raw);
        if (apelido is not null)
            return apelido;

        return ComunicadosEspeciaisTemplateApelido.NormalizeApelidoOrThrow(raw);
    }

    private static void ValidateSaveRequest(
        ComunicadoEspecialTemplateSaveRequest request,
        string? apelido,
        bool isLegacy)
    {
        if (string.IsNullOrWhiteSpace(request.Nome))
            throw new InvalidOperationException("Informe o nome do template.");
        if (string.IsNullOrWhiteSpace(request.HtmlBody))
            throw new InvalidOperationException("Informe o HTML do template.");
        if (apelido is null && string.IsNullOrWhiteSpace(request.Tipo))
            throw new InvalidOperationException("Informe o apelido do layout.");
        if (!isLegacy && string.IsNullOrWhiteSpace(request.Subject))
            throw new InvalidOperationException("Informe o assunto do e-mail.");
    }

    private sealed class TemplateRow
    {
        public Guid TemplateId { get; set; }
        public string Nome { get; set; } = "";
        public string Tipo { get; set; } = "";
        public string HtmlBody { get; set; } = "";
        public string? Subject { get; set; }
        public bool IsActive { get; set; }
        public bool UsaTimestamp { get; set; } = true;
        public int Version { get; set; }
        public string? LegacyFileName { get; set; }
        public string CreatedBy { get; set; } = "";
        public DateTime CreatedAt { get; set; }
        public string? UpdatedBy { get; set; }
        public DateTime? UpdatedAt { get; set; }
    }

    private sealed class VariableRow
    {
        public int VariableId { get; set; }
        public string Placeholder { get; set; } = "";
        public string Source { get; set; } = "";
        public string? ColumnName { get; set; }
        public string? ConfigKey { get; set; }
        public string? ComputedKey { get; set; }
        public string? DefaultValue { get; set; }
        public bool Required { get; set; }
        public int SortOrder { get; set; }
    }
}
