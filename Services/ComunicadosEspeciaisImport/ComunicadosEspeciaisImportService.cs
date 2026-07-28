using System.Security.Cryptography;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using SendDoc.Api.Services;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

public sealed class ComunicadosEspeciaisImportService : IComunicadosEspeciaisImportService
{
    private readonly IConfiguration _configuration;
    private readonly IAzureBlobService _blobService;
    private readonly ComunicadosEspeciaisPreviewRenderer _previewRenderer;
    private readonly ComunicadosEspeciaisImportReleaseService _releaseService;
    private readonly ICertificateComunicadoNovoService _certificatePdfService;
    private readonly IComunicadosEspeciaisTemplateService _templateService;
    private readonly string _htmlOutDir;
    private readonly int _maxRows;
    private readonly int _maxFileBytes;
    private readonly string _blobPrefix;

    public ComunicadosEspeciaisImportService(
        IConfiguration configuration,
        IAzureBlobService blobService,
        ComunicadosEspeciaisPreviewRenderer previewRenderer,
        ComunicadosEspeciaisImportReleaseService releaseService,
        ICertificateComunicadoNovoService certificatePdfService,
        IComunicadosEspeciaisTemplateService templateService,
        IWebHostEnvironment env)
    {
        _configuration = configuration;
        _blobService = blobService;
        _previewRenderer = previewRenderer;
        _releaseService = releaseService;
        _certificatePdfService = certificatePdfService;
        _templateService = templateService;
        var webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");

        string GetCfg(string key, string? fallbackSectionKey = null)
        {
            var v = configuration.GetSection($"CertificadoComunicadoNovo:{key}").Value;
            if (string.IsNullOrWhiteSpace(v) && !string.IsNullOrWhiteSpace(fallbackSectionKey))
                v = configuration.GetSection($"Certificado:{fallbackSectionKey}").Value;
            return v ?? string.Empty;
        }

        _htmlOutDir = GetCfg("HtmlOutDir", "HtmlOutDir");
        if (string.IsNullOrWhiteSpace(_htmlOutDir))
            _htmlOutDir = Path.Combine(webRoot, "resources", "cert");
        try { Directory.CreateDirectory(_htmlOutDir); } catch { }

        _maxRows = Math.Max(1, configuration.GetValue("ComunicadosEspeciaisImport:MaxRows", 1000));
        _maxFileBytes = Math.Max(1024, configuration.GetValue("ComunicadosEspeciaisImport:MaxFileBytes", 5 * 1024 * 1024));
        _blobPrefix = configuration.GetSection("ComunicadosEspeciaisImport:BlobPrefix").Value?.Trim().Trim('/')
            ?? "COMUNICADOS/IMPORT/DRAFT";
    }

    public async Task<(ImportUploadResult? Result, IReadOnlyList<string> Errors)> UploadAndValidateAsync(
        string tipo,
        string fileName,
        byte[] fileBytes,
        string importedBy,
        CancellationToken ct)
    {
        var errors = new List<string>();
        var normalizedTarget = ComunicadosEspeciaisImportValidator.NormalizeImportTarget(tipo);
        if (normalizedTarget is null)
        {
            errors.Add("Layout invalido.");
            return (null, errors);
        }

        if (fileBytes.Length == 0)
        {
            errors.Add("Arquivo vazio.");
            return (null, errors);
        }

        if (fileBytes.Length > _maxFileBytes)
        {
            errors.Add($"Arquivo excede o tamanho maximo permitido ({_maxFileBytes} bytes).");
            return (null, errors);
        }

        if (!fileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("Somente arquivos .xlsx sao aceitos.");
            return (null, errors);
        }

        var activeTemplate = await _templateService.GetActiveAsync(normalizedTarget, ct);
        if (activeTemplate is null)
        {
            errors.Add($"Nenhum template ativo encontrado para o layout '{normalizedTarget}'.");
            return (null, errors);
        }

        var validation = ComunicadosEspeciaisImportValidator.Validate(
            fileBytes,
            normalizedTarget,
            _maxRows,
            activeTemplate.Variables);
        if (!validation.IsValid)
            return (null, validation.Errors);

        var draftId = Guid.NewGuid();
        var safeName = Path.GetFileName(fileName);
        var blobPath = $"{_blobPrefix}/{draftId:N}/source.xlsx";
        var hash = SHA256.HashData(fileBytes);

        await _blobService.UploadAsync(blobPath, fileBytes, ct);

        var connectionString = _configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection nao configurada.");

        await using var cn = new SqlConnection(connectionString);
        await cn.ExecuteAsync(new CommandDefinition(@"
INSERT INTO dbo.ComunicadoEspecial_ImportDraft
    (DraftId, Tipo, FileName, BlobPath, Status, [RowCount], ImportedBy, ImportedAt, FileHash)
VALUES
    (@DraftId, @Tipo, @FileName, @BlobPath, 'Draft', @TotalRows, @ImportedBy, SYSUTCDATETIME(), @FileHash);",
            new
            {
                DraftId = draftId,
                Tipo = normalizedTarget,
                FileName = safeName,
                BlobPath = blobPath,
                TotalRows = validation.Rows.Count,
                ImportedBy = importedBy,
                FileHash = hash
            },
            cancellationToken: ct));

        var dto = new ImportDraftDto(
            draftId,
            normalizedTarget,
            safeName,
            "Draft",
            validation.Rows.Count,
            importedBy,
            DateTime.UtcNow);

        return (new ImportUploadResult(dto), Array.Empty<string>());
    }

    public async Task<ImportDraftDto?> GetDraftAsync(Guid draftId, CancellationToken ct)
    {
        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
            return null;

        await using var cn = new SqlConnection(connectionString);
        return await cn.QueryFirstOrDefaultAsync<ImportDraftDto>(new CommandDefinition(@"
SELECT
    DraftId,
    Tipo,
    FileName,
    Status,
    [RowCount] AS TotalRows,
    ImportedBy,
    ImportedAt
FROM dbo.ComunicadoEspecial_ImportDraft
WHERE DraftId = @DraftId;",
            new { DraftId = draftId },
            cancellationToken: ct));
    }

    public async Task<bool> CancelDraftAsync(Guid draftId, CancellationToken ct)
    {
        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
            return false;

        await using var cn = new SqlConnection(connectionString);
        var blobPath = await cn.QueryFirstOrDefaultAsync<string>(new CommandDefinition(@"
SELECT BlobPath
FROM dbo.ComunicadoEspecial_ImportDraft
WHERE DraftId = @DraftId;",
            new { DraftId = draftId },
            cancellationToken: ct));

        if (string.IsNullOrWhiteSpace(blobPath))
            return false;

        await _blobService.DeleteIfExistsAsync(blobPath, ct);
        ComunicadosEspeciaisPreviewPdfCleanup.CleanupDraftArtifacts(draftId, _htmlOutDir);
        ComunicadosEspeciaisPreviewPdfCleanup.CleanupSharedConversionArtifacts(_htmlOutDir);

        var deleted = await cn.ExecuteAsync(new CommandDefinition(@"
DELETE FROM dbo.ComunicadoEspecial_ImportDraft
WHERE DraftId = @DraftId;",
            new { DraftId = draftId },
            cancellationToken: ct));

        return deleted > 0;
    }

    public async Task<byte[]?> GeneratePreviewPdfAsync(Guid draftId, CancellationToken ct)
    {
        var draft = await GetDraftAsync(draftId, ct);
        if (draft is null)
            return null;

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
            return null;

        await using var cn = new SqlConnection(connectionString);
        var blobPath = await cn.QueryFirstOrDefaultAsync<string>(new CommandDefinition(@"
SELECT BlobPath
FROM dbo.ComunicadoEspecial_ImportDraft
WHERE DraftId = @DraftId;",
            new { DraftId = draftId },
            cancellationToken: ct));

        if (string.IsNullOrWhiteSpace(blobPath))
            return null;

        await using var stream = await _blobService.TryDownloadAsync(blobPath, ct);
        if (stream is null)
            return null;

        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();
        var normalizedTarget = ComunicadosEspeciaisImportValidator.NormalizeImportTarget(draft.Tipo)
            ?? draft.Tipo;
        var sheetKey = ComunicadosEspeciaisImportValidator.SheetReadKey(normalizedTarget);
        var rows = ComunicadosEspeciaisXlsxReader.ReadSheet(bytes, sheetKey);
        if (rows.Count == 0)
            return null;

        var active = await _templateService.GetActiveAsync(normalizedTarget, ct);
        if (active is null)
            return null;

        var html = _previewRenderer.RenderPreviewHtmlAsync(active, rows[0], rows, 0);
        html = await _previewRenderer.PrepareForPdfAsync(html, ct);

        var previewName = $"PREVIEW-{draftId:N}";
        var pdfPath = await _certificatePdfService.TryGenerateHtmlPdfAsync(html, previewName, ct);
        if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath))
            return null;

        var pdfBytes = await File.ReadAllBytesAsync(pdfPath, ct);
        CertificatePdfSupport.TryDeleteWorkDirectory(Directory.GetParent(pdfPath)?.FullName);
        ComunicadosEspeciaisPreviewPdfCleanup.CleanupDraftArtifacts(draftId, _htmlOutDir);
        ComunicadosEspeciaisPreviewPdfCleanup.CleanupSharedConversionArtifacts(_htmlOutDir);
        return pdfBytes is { Length: > 0 } ? pdfBytes : null;
    }

    public Task<(ImportReleaseResult? Result, IReadOnlyList<string> Errors)> ReleaseDraftAsync(
        Guid draftId,
        string releasedBy,
        bool allowDuplicateSourceHash,
        CancellationToken ct) =>
        _releaseService.ReleaseDraftAsync(draftId, releasedBy, allowDuplicateSourceHash, ct);
}
