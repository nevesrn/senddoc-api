using System.Data.Common;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using SendDoc.Api.Services.ComunicadosEspeciaisImport;

namespace SendDoc.Api.Services.Telegramas;

public sealed class TelegramaTemplateService : ITelegramaTemplateService
{
    private readonly string _connectionString;
    private readonly string _webRoot;
    private readonly ComunicadosEspeciaisNdiSpOptions _ndi;

    public TelegramaTemplateService(IConfiguration configuration, IWebHostEnvironment env)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection nao configurada.");
        _webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
        _ndi = ComunicadosEspeciaisNdiSpOptions.From(configuration.GetSection("NdiSp"));
    }

    public async Task<IReadOnlyList<ComunicadoEspecialTemplateListItemDto>> ListAsync(string? tipo, CancellationToken ct)
    {
        await using var cn = new SqlConnection(_connectionString);
        var normalizedFilter = string.IsNullOrWhiteSpace(tipo)
            ? null
            : ComunicadosEspeciaisTemplateApelido.NormalizeApelido(tipo);

        var rows = await cn.QueryAsync<ComunicadoEspecialTemplateListItemDto>(new CommandDefinition(@"
SELECT TemplateId, Nome, Tipo, Subject, IsActive, CAST(1 AS bit) AS UsaTimestamp, Version, UpdatedBy, UpdatedAt
FROM dbo.Telegrama_Template
WHERE (@Tipo IS NULL OR Tipo = @Tipo)
ORDER BY Tipo, IsActive DESC, UpdatedAt DESC, CreatedAt DESC;",
            new { Tipo = normalizedFilter },
            cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<ComunicadoEspecialTemplateDto?> GetAsync(Guid templateId, CancellationToken ct)
    {
        await using var cn = new SqlConnection(_connectionString);
        var row = await cn.QueryFirstOrDefaultAsync<TemplateRow>(new CommandDefinition(@"
SELECT TemplateId, Nome, Tipo, HtmlBody, Subject, IsActive, Version,
       CreatedBy, CreatedAt, UpdatedBy, UpdatedAt
FROM dbo.Telegrama_Template
WHERE TemplateId = @TemplateId;",
            new { TemplateId = templateId },
            cancellationToken: ct));
        if (row is null)
            return null;

        var variables = await LoadVariablesAsync(cn, null, templateId, ct);
        return ToDto(row, variables);
    }

    public async Task<ComunicadoEspecialTemplateDto> CreateAsync(
        ComunicadoEspecialTemplateSaveRequest request,
        string user,
        CancellationToken ct)
    {
        var apelido = ComunicadosEspeciaisTemplateApelido.NormalizeApelidoOrThrow(request.Tipo, rejectLegacyForNewTemplate: true);
        ValidateSaveRequest(request);

        var id = Guid.NewGuid();
        var variables = NormalizeVariables(request.Variables);

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = await cn.BeginTransactionAsync(ct);

        if (request.Activate)
        {
            await cn.ExecuteAsync(new CommandDefinition(
                "UPDATE dbo.Telegrama_Template SET IsActive = 0 WHERE Tipo = @Tipo AND IsActive = 1;",
                new { Tipo = apelido },
                transaction: tx,
                cancellationToken: ct));
        }

        await cn.ExecuteAsync(new CommandDefinition(@"
INSERT INTO dbo.Telegrama_Template
    (TemplateId, Nome, Tipo, HtmlBody, Subject, IsActive, Version, CreatedBy, UpdatedAt, UpdatedBy)
VALUES
    (@TemplateId, @Nome, @Tipo, @HtmlBody, @Subject, @IsActive, 1, @CreatedBy, SYSUTCDATETIME(), @CreatedBy);",
            new
            {
                TemplateId = id,
                Nome = request.Nome.Trim(),
                Tipo = apelido,
                HtmlBody = request.HtmlBody,
                Subject = string.IsNullOrWhiteSpace(request.Subject) ? null : request.Subject.Trim(),
                IsActive = request.Activate,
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
        ValidateSaveRequest(request);
        var variables = NormalizeVariables(request.Variables);

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = await cn.BeginTransactionAsync(ct);

        var current = await cn.QueryFirstOrDefaultAsync<TemplateRow>(new CommandDefinition(@"
SELECT TemplateId, Nome, Tipo, HtmlBody, Subject, IsActive, Version,
       CreatedBy, CreatedAt, UpdatedBy, UpdatedAt
FROM dbo.Telegrama_Template
WHERE TemplateId = @TemplateId;",
            new { TemplateId = templateId },
            transaction: tx,
            cancellationToken: ct));
        if (current is null)
            return null;

        if (request.Activate)
        {
            await cn.ExecuteAsync(new CommandDefinition(
                "UPDATE dbo.Telegrama_Template SET IsActive = 0 WHERE Tipo = @Tipo AND TemplateId <> @TemplateId;",
                new { Tipo = current.Tipo, TemplateId = templateId },
                transaction: tx,
                cancellationToken: ct));
        }

        await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Telegrama_Template
SET Nome = @Nome,
    HtmlBody = @HtmlBody,
    Subject = @Subject,
    IsActive = CASE WHEN @Activate = 1 THEN 1 ELSE IsActive END,
    Version = Version + 1,
    UpdatedBy = @UpdatedBy,
    UpdatedAt = SYSUTCDATETIME()
WHERE TemplateId = @TemplateId;",
            new
            {
                TemplateId = templateId,
                Nome = request.Nome.Trim(),
                HtmlBody = request.HtmlBody,
                Subject = string.IsNullOrWhiteSpace(request.Subject) ? null : request.Subject.Trim(),
                Activate = request.Activate ? 1 : 0,
                UpdatedBy = user
            },
            transaction: tx,
            cancellationToken: ct));

        await cn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM dbo.Telegrama_TemplateVariable WHERE TemplateId = @TemplateId;",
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
            "SELECT Tipo FROM dbo.Telegrama_Template WHERE TemplateId = @TemplateId;",
            new { TemplateId = templateId },
            transaction: tx,
            cancellationToken: ct));
        if (string.IsNullOrWhiteSpace(tipoValue))
            return false;

        await cn.ExecuteAsync(new CommandDefinition(
            "UPDATE dbo.Telegrama_Template SET IsActive = 0 WHERE Tipo = @Tipo;",
            new { Tipo = tipoValue },
            transaction: tx,
            cancellationToken: ct));

        var affected = await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Telegrama_Template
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

        await cn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM dbo.Telegrama_TemplateVariable WHERE TemplateId = @TemplateId;",
            new { TemplateId = templateId },
            transaction: tx,
            cancellationToken: ct));

        var affected = await cn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM dbo.Telegrama_Template WHERE TemplateId = @TemplateId;",
            new { TemplateId = templateId },
            transaction: tx,
            cancellationToken: ct));

        await tx.CommitAsync(ct);
        return affected > 0;
    }

    public async Task<ComunicadoEspecialTemplatePreviewResponse> PreviewAsync(
        ComunicadoEspecialTemplatePreviewRequest request,
        CancellationToken ct)
    {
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
            throw new InvalidOperationException("Informe o HTML ou o template.");
        }

        var values = request.Values is { Count: > 0 }
            ? new Dictionary<string, string>(request.Values, StringComparer.OrdinalIgnoreCase)
            : ComunicadosEspeciaisVariableResolver.ResolveSample(
                string.IsNullOrWhiteSpace(request.Tipo) ? "TELEGRAMA" : request.Tipo,
                variables,
                _ndi);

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

        var rows = ComunicadosEspeciaisXlsxReader.ReadSheet(fileBytes, "TELEGRAMA");
        if (rows.Count == 0)
            throw new InvalidOperationException("Planilha sem linhas de dados.");

        var idx = Math.Clamp(rowIndex, 0, rows.Count - 1);
        var values = ComunicadosEspeciaisVariableResolver.Resolve(
            tpl.Variables,
            rows[idx],
            _ndi,
            new ComunicadosEspeciaisVariableResolveOptions { PreviewMode = true });

        var rendered = ComunicadosEspeciaisTemplateHtml.Render(tpl.HtmlBody, values);
        rendered = await ComunicadosEspeciaisHtmlImageInliner.PrepareHtmlForPreviewAsync(rendered, _webRoot, ct);
        return new ComunicadoEspecialTemplatePreviewResponse(
            rendered,
            ComunicadosEspeciaisTemplateHtml.ExtractPlaceholders(tpl.HtmlBody),
            values);
    }

    public IReadOnlyList<ComunicadoEspecialTemplateVariableDto> VariablesFromXlsxHeaders(byte[] fileBytes)
    {
        var headers = ComunicadosEspeciaisXlsxReader.ReadHeaderKeys(fileBytes, "TELEGRAMA");
        if (headers.Count == 0)
            throw new InvalidOperationException("Planilha sem cabecalho na primeira linha.");

        var contactSet = new HashSet<string>(
            ComunicadosEspeciaisSpreadsheetSchema.ContactColumns,
            StringComparer.OrdinalIgnoreCase)
        {
            "EMAIL", "WHATSAPP", "NOME", "NOMEDESTINATARIO"
        };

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
            throw new InvalidOperationException("Nenhuma coluna de dados encontrada (excluindo e-mail e WhatsApp).");

        return list;
    }

    private static async Task<IReadOnlyList<ComunicadoEspecialTemplateVariableDto>> LoadVariablesAsync(
        SqlConnection cn,
        SqlTransaction? tx,
        Guid templateId,
        CancellationToken ct)
    {
        var rows = await cn.QueryAsync<VariableRow>(new CommandDefinition(@"
SELECT VariableId, Placeholder, Source, ColumnName, ConfigKey, ComputedKey, DefaultValue, Required, SortOrder
FROM dbo.Telegrama_TemplateVariable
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

    private static async Task InsertVariablesAsync(
        SqlConnection cn,
        DbTransaction? tx,
        Guid templateId,
        IReadOnlyList<ComunicadoEspecialTemplateVariableDto> variables,
        CancellationToken ct)
    {
        foreach (var variable in variables.OrderBy(v => v.SortOrder))
        {
            await cn.ExecuteAsync(new CommandDefinition(@"
INSERT INTO dbo.Telegrama_TemplateVariable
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
        IReadOnlyList<ComunicadoEspecialTemplateVariableDto>? variables)
    {
        if (variables is null or { Count: 0 })
            return Array.Empty<ComunicadoEspecialTemplateVariableDto>();

        return variables
            .Where(v => !string.IsNullOrWhiteSpace(v.Placeholder))
            .Select((v, idx) => new ComunicadoEspecialTemplateVariableDto(
                v.VariableId,
                v.Placeholder.Trim(),
                string.IsNullOrWhiteSpace(v.Source) ? "column" : v.Source.Trim().ToLowerInvariant(),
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
            true,
            row.Version,
            null,
            row.CreatedBy,
            row.CreatedAt,
            row.UpdatedBy,
            row.UpdatedAt,
            placeholders.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
            variables);
    }

    private static void ValidateSaveRequest(ComunicadoEspecialTemplateSaveRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Nome))
            throw new InvalidOperationException("Informe o nome do template.");
        if (string.IsNullOrWhiteSpace(request.HtmlBody))
            throw new InvalidOperationException("Informe o HTML do template.");
        if (string.IsNullOrWhiteSpace(request.Tipo))
            throw new InvalidOperationException("Informe o apelido do layout.");
        if (string.IsNullOrWhiteSpace(request.Subject))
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
        public int Version { get; set; }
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
