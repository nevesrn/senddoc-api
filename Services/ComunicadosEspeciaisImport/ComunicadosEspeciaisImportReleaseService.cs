using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using SendDoc.Api.Services;
using SendDoc.Api.Services.ComunicadosEspeciaisSequence;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

public sealed class ComunicadosEspeciaisImportReleaseService
{
    private const int ProgressUpdateEvery = 25;

    private readonly IConfiguration _configuration;
    private readonly IAzureBlobService _blobService;
    private readonly ComunicadosEspeciaisBatchRenderer _batchRenderer;
    private readonly IComunicadosEspeciaisTemplateService _templateService;
    private readonly ComunicadosEspeciaisSerproStamper _stamper;
    private readonly ComunicadosEspeciaisEmailQueuePublisher _queuePublisher;
    private readonly string _joinBlobPrefix;
    private readonly string _stampBlobPrefix;
    private readonly string _templatePublicBaseUrl;
    private readonly string _webRoot;
    private readonly string _contentRoot;
    private readonly bool _releaseViaStampWorker;

    public ComunicadosEspeciaisImportReleaseService(
        IConfiguration configuration,
        IAzureBlobService blobService,
        ComunicadosEspeciaisBatchRenderer batchRenderer,
        IComunicadosEspeciaisTemplateService templateService,
        ComunicadosEspeciaisSerproStamper stamper,
        ComunicadosEspeciaisEmailQueuePublisher queuePublisher,
        IWebHostEnvironment env)
    {
        _configuration = configuration;
        _blobService = blobService;
        _batchRenderer = batchRenderer;
        _templateService = templateService;
        _stamper = stamper;
        _queuePublisher = queuePublisher;
        _webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
        _contentRoot = env.ContentRootPath;
        _templatePublicBaseUrl = ComunicadosEspeciaisTemplateUrls.ResolvePublicBaseUrl(configuration);
        _joinBlobPrefix = configuration.GetSection("ComunicadosEspeciaisImport:JoinBlobPrefix").Value?.Trim().Trim('/')
            ?? "COMUNICADOS";
        _stampBlobPrefix = configuration.GetSection("ComunicadosEspeciaisImport:StampBlobPrefix").Value?.Trim().Trim('/')
            ?? "COMUNICADOS/IMPORT/STAMP";
        _releaseViaStampWorker = configuration.GetValue("ComunicadosEspeciaisImport:ReleaseViaStampWorker", false);
    }

    public async Task<Guid?> PickNextQueuedReleaseAsync(CancellationToken ct)
    {
        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
            return null;

        await using var cn = new SqlConnection(connectionString);
        // Claim exclusivo: sem isso, API local + Portal (ou dois polls) processam o mesmo
        // rascunho e geram dois lotes (um com carimbo, outro sem).
        return await cn.QueryFirstOrDefaultAsync<Guid?>(new CommandDefinition(@"
;WITH next AS (
    SELECT TOP (1) DraftId
    FROM dbo.ComunicadoEspecial_ImportDraft WITH (READPAST, UPDLOCK, ROWLOCK)
    WHERE Status IN (N'Releasing', N'ReleaseProcessing')
      AND (
            ISNULL(ReleaseProcessed, 0) = 0
            OR (ReleaseProcessed = -1 AND ReleaseStartedAt < DATEADD(minute, -15, SYSUTCDATETIME()))
          )
    ORDER BY ReleaseStartedAt
)
UPDATE d
   SET ReleaseProcessed = -1,
       Status = N'ReleaseProcessing'
OUTPUT INSERTED.DraftId
FROM dbo.ComunicadoEspecial_ImportDraft d
INNER JOIN next n ON n.DraftId = d.DraftId;",
            cancellationToken: ct));
    }

    public async Task<(ImportReleaseEnqueueResult? Result, IReadOnlyList<string> Errors)> EnqueueReleaseAsync(
        Guid draftId,
        string releasedBy,
        bool allowDuplicateSourceHash,
        bool emailOnly,
        CancellationToken ct)
    {
        var errors = new List<string>();
        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            errors.Add("ConnectionStrings:DefaultConnection nao configurada.");
            return (null, errors);
        }

        await using var cn = new SqlConnection(connectionString);
        var timestampSelect = await ColumnExistsAsync(cn, null, "ComunicadoEspecial_ImportDraft", "UsaTimestamp", ct)
            ? "UsaTimestamp"
            : "CAST(1 AS bit) AS UsaTimestamp";
        var draft = await cn.QueryFirstOrDefaultAsync<DraftReleaseRow>(new CommandDefinition($@"
SELECT DraftId, Tipo, FileName, BlobPath, Status, [RowCount] AS TotalRows, FileHash,
       ReleaseLoteId, ReleaseError, {timestampSelect}
FROM dbo.ComunicadoEspecial_ImportDraft
WHERE DraftId = @DraftId;",
            new { DraftId = draftId },
            cancellationToken: ct));

        if (draft is null)
        {
            errors.Add("Rascunho nao encontrado.");
            return (null, errors);
        }

        if (string.Equals(draft.Status, "Released", StringComparison.OrdinalIgnoreCase) && draft.ReleaseLoteId.HasValue)
        {
            return (new ImportReleaseEnqueueResult(
                draftId,
                "Released",
                draft.TotalRows,
                draft.ReleaseLoteId.Value,
                draft.FileName,
                false), Array.Empty<string>());
        }

        if (string.Equals(draft.Status, "Releasing", StringComparison.OrdinalIgnoreCase)
            || string.Equals(draft.Status, "ReleaseProcessing", StringComparison.OrdinalIgnoreCase))
        {
            return (new ImportReleaseEnqueueResult(
                draftId,
                draft.Status,
                draft.TotalRows,
                null,
                draft.FileName,
                false), Array.Empty<string>());
        }

        if (!string.Equals(draft.Status, "Draft", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("Rascunho nao esta disponivel para liberacao.");
            if (!string.IsNullOrWhiteSpace(draft.ReleaseError))
                errors.Add(draft.ReleaseError);
            return (null, errors);
        }

        // Na Validar, vale o template ativo agora — nao o snapshot velho do upload.
        var usaTimestamp = await ResolveUsaTimestampAsync(draft.Tipo, null, ct);
        if (!ValidateReleaseConfiguration(errors, usaTimestamp))
            return (null, errors);

        var preflight = await ValidateDraftForReleaseAsync(cn, draft, allowDuplicateSourceHash, ct);
        if (preflight.Errors.Count > 0)
            return (null, preflight.Errors);

        var hasDraftTimestamp = await ColumnExistsAsync(cn, null, "ComunicadoEspecial_ImportDraft", "UsaTimestamp", ct);
        var updated = await cn.ExecuteAsync(new CommandDefinition($@"
UPDATE dbo.ComunicadoEspecial_ImportDraft
   SET Status = 'ReleaseProcessing',
       ReleaseRequestedBy = @ReleasedBy,
       ReleaseAllowDuplicate = @AllowDuplicate,
       ReleaseEmailOnly = @EmailOnly,
       ReleaseStartedAt = SYSUTCDATETIME(),
       ReleaseCompletedAt = NULL,
       ReleaseProcessed = 0,
       ReleaseLoteId = NULL,
       ReleaseError = NULL
       {(hasDraftTimestamp ? ", UsaTimestamp = @UsaTimestamp" : "")}
 WHERE DraftId = @DraftId AND Status = 'Draft';",
            new
            {
                DraftId = draftId,
                ReleasedBy = ComunicadosEspeciaisRowHelpers.Trunc(releasedBy, 200),
                AllowDuplicate = allowDuplicateSourceHash,
                EmailOnly = emailOnly,
                UsaTimestamp = usaTimestamp
            },
            cancellationToken: ct));

        if (updated == 0)
        {
            errors.Add("Rascunho ja esta sendo processado ou foi liberado.");
            return (null, errors);
        }

        return (new ImportReleaseEnqueueResult(
            draftId,
            "ReleaseProcessing",
            draft.TotalRows,
            null,
            draft.FileName,
            true), Array.Empty<string>());
    }

    public async Task<(ImportReleaseResult? Result, IReadOnlyList<string> Errors)> ProcessQueuedReleaseAsync(
        Guid draftId,
        CancellationToken ct)
    {
        var errors = new List<string>();
        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            errors.Add("ConnectionStrings:DefaultConnection nao configurada.");
            await MarkReleaseFailedAsync(draftId, errors[0], ct);
            return (null, errors);
        }

        await using var cn = new SqlConnection(connectionString);
        var timestampSelect = await ColumnExistsAsync(cn, null, "ComunicadoEspecial_ImportDraft", "UsaTimestamp", ct)
            ? "UsaTimestamp"
            : "CAST(1 AS bit) AS UsaTimestamp";
        var draft = await cn.QueryFirstOrDefaultAsync<DraftReleaseRow>(new CommandDefinition($@"
SELECT DraftId, Tipo, FileName, BlobPath, Status, [RowCount] AS TotalRows, FileHash,
       ReleaseRequestedBy, ReleaseAllowDuplicate, ReleaseEmailOnly, ReleaseLoteId, ReleaseError,
       {timestampSelect}
FROM dbo.ComunicadoEspecial_ImportDraft
WHERE DraftId = @DraftId AND Status IN (N'Releasing', N'ReleaseProcessing');",
            new { DraftId = draftId },
            cancellationToken: ct));

        if (draft is null)
            return (null, new[] { "Rascunho nao esta na fila de liberacao." });

        var releasedBy = string.IsNullOrWhiteSpace(draft.ReleaseRequestedBy) ? "desconhecido" : draft.ReleaseRequestedBy;
        var allowDuplicate = draft.ReleaseAllowDuplicate == true
            || _configuration.GetValue("ComunicadosEspeciaisImport:AllowDuplicateSourceHash", false);

        try
        {
            var fileBytes = await LoadDraftBytesAsync(draft.DraftId, draft.BlobPath, ct);
            if (draft.FileHash is { Length: > 0 })
            {
                var currentHash = System.Security.Cryptography.SHA256.HashData(fileBytes);
                if (!currentHash.AsSpan().SequenceEqual(draft.FileHash))
                    throw new InvalidOperationException("Arquivo do rascunho foi alterado no storage.");
            }

            var sheetKey = ComunicadosEspeciaisImportValidator.SheetReadKey(draft.Tipo);
            var rows = ComunicadosEspeciaisXlsxReader.ReadSheet(fileBytes, sheetKey);
            if (rows.Count == 0)
                throw new InvalidOperationException("Planilha sem linhas de dados.");

            var emailOnly = draft.ReleaseEmailOnly
                ?? _configuration.GetValue("ComunicadosEspeciaisImport:EmailOnly", true);

            var releaseItems = await _batchRenderer.BuildReleaseItemsAsync(draft.Tipo, rows, emailOnly, ct);
            if (releaseItems.Count == 0)
            {
                throw new InvalidOperationException(emailOnly
                    ? "Nenhum registro com e-mail valido encontrado na planilha (modo somente e-mail)."
                    : "Nenhum registro valido com contato (e-mail ou WhatsApp) encontrado na planilha.");
            }

            var sourceHash = draft.FileHash is { Length: > 0 }
                ? draft.FileHash
                : System.Security.Cryptography.SHA256.HashData(fileBytes);

            if (!allowDuplicate && await ExistsLoteByHashAsync(cn, sourceHash, ct))
            {
                throw new InvalidOperationException(
                    "Este arquivo ja foi importado anteriormente (hash duplicado). " +
                    "Marque a opcao de reenvio ou altere o conteudo da planilha.");
            }

            var templateId = _configuration.GetSection("SendGrid:TemplateId").Value
                ?? throw new InvalidOperationException("Configure SendGrid:TemplateId para liberar envio.");

            var usaTimestamp = await ResolveUsaTimestampAsync(draft.Tipo, draft.UsaTimestamp, ct);

            if (_releaseViaStampWorker && usaTimestamp)
                return await ProcessPendingStampReleaseAsync(
                    draftId,
                    draft,
                    releasedBy,
                    releaseItems,
                    sourceHash,
                    templateId,
                    ct);

            return await ProcessDirectReleaseAsync(
                draftId,
                draft,
                releasedBy,
                releaseItems,
                sourceHash,
                templateId,
                usaTimestamp,
                ct);
        }
        catch (Exception ex)
        {
            var message = "Falha ao liberar envio: " + FormatStorageError(ex);
            await MarkReleaseFailedAsync(draftId, message, ct);
            errors.Add(message);
            return (null, errors);
        }
    }

    private async Task<(ImportReleaseResult? Result, IReadOnlyList<string> Errors)> ProcessDirectReleaseAsync(
        Guid draftId,
        DraftReleaseRow draft,
        string releasedBy,
        IReadOnlyList<ComunicadosEspeciaisReleaseItem> releaseItems,
        byte[] sourceHash,
        string templateId,
        bool usaTimestamp,
        CancellationToken ct)
    {
        var connectionString = _configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection nao configurada.");

        await using var cn = new SqlConnection(connectionString);
        await cn.OpenAsync(ct);
        var schema = await LoadSchemaFlagsAsync(cn, null, ct);

        long loteId;
        await using (var txLote = (SqlTransaction)await cn.BeginTransactionAsync(ct))
        {
            loteId = await cn.ExecuteScalarAsync<long>(new CommandDefinition(@"
INSERT INTO dbo.ComunicadoEspecial_Lote (FileName, FilePath, SourceHash, Tipo, ImportedAt)
OUTPUT INSERTED.LoteId
VALUES (@FileName, @FilePath, @Hash, @Tipo, SYSUTCDATETIME());",
                new
                {
                    FileName = ComunicadosEspeciaisRowHelpers.Trunc(draft.FileName, 260),
                    FilePath = ComunicadosEspeciaisRowHelpers.Trunc(draft.BlobPath, 500),
                    Hash = sourceHash,
                    Tipo = draft.Tipo
                },
                transaction: txLote,
                cancellationToken: ct));
            await txLote.CommitAsync(ct);
        }

        var generated = 0;
        var total = releaseItems.Count;
        try
        {
            foreach (var item in releaseItems)
            {
                ct.ThrowIfCancellationRequested();

                var contact = item.Contact;
                var email1 = ComunicadoEspecialContactSequence.NormalizeEmail(item.Email);
                var email2 = contact?.Email2;
                var email3 = contact?.Email3;
                var whatsapp1 = contact?.Whatsapp1;
                var whatsapp2 = contact?.Whatsapp2;

                var firstStep = ComunicadoEspecialContactSequence.GetFirstStep(email1, email2, email3, whatsapp1, whatsapp2)
                    ?? throw new InvalidOperationException($"Registro {item.Codigo} sem contato valido.");

                var queueEmail = ComunicadoEspecialContactSequence.IsEmailStep(firstStep);
                var emailForJson = queueEmail
                    ? ComunicadoEspecialContactSequence.GetValueAtStep(firstStep, email1, email2, email3, whatsapp1, whatsapp2)!
                    : ComunicadoEspecialContactSequence.ArchivePlaceholderEmail(item.Codigo);

                var emailHtml = ComunicadosEspeciaisHtmlImageInliner.PrepareHtmlForEmail(
                    item.Html,
                    _templatePublicBaseUrl);
                var pdfHtml = await ComunicadosEspeciaisHtmlImageInliner.PrepareHtmlForPdfAsync(
                    item.Html,
                    _webRoot,
                    _configuration,
                    ct);

                var notification = ComunicadosEspeciaisSendGridJsonBuilder.Create(
                    templateId,
                    item.Codigo,
                    item.CodigoExibicao,
                    emailForJson,
                    item.NomeRemetente,
                    item.RemetenteEmail,
                    item.Subject,
                    emailHtml,
                    pdfHtml);

                var notificationJson = notification.ToJsonString();
                var prepared = await PrepareNotificationJsonAsync(notificationJson, usaTimestamp, ct);
                var stampedBytes = ComunicadosEspeciaisSendGridJsonBuilder.ToUtf8Bytes(prepared.UpdatedJson);

                var joinJson = ComunicadosEspeciaisSendGridJsonBuilder.BuildJoinJson(
                    item.Codigo,
                    item.Tipo,
                    prepared.UpdatedJson,
                    prepared.StampJson);
                var joinPath = $"{_joinBlobPrefix}/{item.Codigo}.json";
                await _blobService.UploadAsync(joinPath, ComunicadosEspeciaisSendGridJsonBuilder.ToUtf8Bytes(joinJson), ct);

                string? queueBlobPath = queueEmail ? _queuePublisher.QueueBlobPathFor(item.Codigo) : null;
                var initialStatus = queueEmail ? "Pending" : ComunicadoEspecialContactSequence.StatusWhatsAppReady;
                await using (var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct))
                {
                    var registroId = await InsertRegistroAsync(
                        cn, tx, schema, loteId, item, firstStep, initialStatus,
                        ComunicadoEspecialContactSequence.SequenceActive, ct);
                    await InsertEventoAsync(
                        cn, tx, schema, registroId, item, draft.BlobPath, queueBlobPath, joinPath, releasedBy, queueEmail, ct);
                    await tx.CommitAsync(ct);
                }

                if (queueEmail)
                    await _queuePublisher.PublishAsync(stampedBytes, item.Codigo, ct);

                generated++;
                if (generated % ProgressUpdateEvery == 0 || generated == total)
                    await UpdateReleaseProgressAsync(draftId, generated, ct);
            }

            await MarkReleasedAsync(draftId, generated, loteId, ct);
            await TryDeleteDraftBlobAsync(draft.BlobPath, draft.DraftId, ct);

            var releaseFileName = ComunicadosEspeciaisRowHelpers.Trunc(draft.FileName, 260);
            return (new ImportReleaseResult(
                loteId,
                generated,
                releaseFileName,
                $"Arquivo {releaseFileName} com {generated} registro(s), enviado com sucesso."),
                Array.Empty<string>());
        }
        catch (Exception ex) when (generated > 0)
        {
            await MarkReleasedAsync(draftId, generated, loteId, ct);
            await TryDeleteDraftBlobAsync(draft.BlobPath, draft.DraftId, ct);
            var releaseFileName = ComunicadosEspeciaisRowHelpers.Trunc(draft.FileName, 260);
            return (new ImportReleaseResult(
                loteId,
                generated,
                releaseFileName,
                $"Arquivo {releaseFileName} com {generated} registro(s) enviados; interrupcao depois: {FormatStorageError(ex)}"),
                Array.Empty<string>());
        }
    }

    private bool ValidateReleaseConfiguration(List<string> errors, bool requireSerpro)
    {
        var templateId = _configuration.GetSection("SendGrid:TemplateId").Value;
        if (string.IsNullOrWhiteSpace(templateId))
            errors.Add("Configure SendGrid:TemplateId para liberar envio.");

        if (_releaseViaStampWorker && requireSerpro)
        {
            var storageConn = First(
                _configuration.GetSection("AzureStorage:ConnectionString").Value,
                _configuration.GetSection("AzureFiles:ConnectionString").Value);
            if (string.IsNullOrWhiteSpace(storageConn))
                errors.Add("Configure AzureStorage:ConnectionString para liberar envio (payload pre-carimbo).");
        }
        else
        {
            if (requireSerpro && !_stamper.IsConfigured)
            {
                errors.Add(
                    "Serpro nao configurado. Preencha Serpro:BasicAuth, Serpro:CertPath e Serpro:CertPassword " +
                    "(ou SERPRO_BASIC_AUTH, TIMESTAMP_CERT_PATH, TIMESTAMP_CERT_PASSWORD) e confirme que o .pfx existe no servidor.");
            }

            if (!_queuePublisher.IsConfigured)
                errors.Add("Configure AzureStorage:ConnectionString para liberar envio.");
        }

        return errors.Count == 0;
    }

    private async Task<bool> ResolveUsaTimestampAsync(string tipo, bool? draftFlag, CancellationToken ct)
    {
        if (draftFlag.HasValue)
            return draftFlag.Value;

        try
        {
            var active = await _templateService.GetActiveAsync(tipo, ct);
            return active?.UsaTimestamp ?? true;
        }
        catch
        {
            return true;
        }
    }

    private async Task<ComunicadosEspeciaisStampedJson> PrepareNotificationJsonAsync(
        string notificationJson,
        bool usaTimestamp,
        CancellationToken ct)
    {
        if (!usaTimestamp)
        {
            var stripped = ComunicadosEspeciaisSendGridJsonBuilder.StripCarimboPlaceholder(notificationJson);
            return new ComunicadosEspeciaisStampedJson(stripped, "");
        }

        return await _stamper.StampAsync(notificationJson, ct);
    }

    private static string? First(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private async Task<byte[]> LoadDraftBytesAsync(Guid draftId, string blobPath, CancellationToken ct)
    {
        var cached = await ComunicadosEspeciaisDraftLocalCache.TryReadAsync(_contentRoot, draftId, ct);
        if (cached is { Length: > 0 })
            return cached;

        await using var stream = await _blobService.TryDownloadAsync(blobPath, ct);
        if (stream is null)
            throw new InvalidOperationException("Arquivo do rascunho nao encontrado no storage.");

        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();
        if (bytes.Length == 0)
            throw new InvalidOperationException("Arquivo do rascunho veio vazio do storage.");

        try
        {
            await ComunicadosEspeciaisDraftLocalCache.SaveAsync(_contentRoot, draftId, bytes, ct);
        }
        catch
        {
            // cache e best-effort
        }

        return bytes;
    }

    private static string FormatStorageError(Exception ex)
    {
        var inner = ex.InnerException ?? ex;
        var detail = inner.Message;
        if (inner is Azure.RequestFailedException azure)
            detail = $"Azure {azure.Status} {azure.ErrorCode}: {azure.Message}";
        return string.IsNullOrWhiteSpace(detail) ? ex.Message : detail;
    }

    private async Task<(ImportReleaseResult? Result, IReadOnlyList<string> Errors)> ProcessPendingStampReleaseAsync(
        Guid draftId,
        DraftReleaseRow draft,
        string releasedBy,
        IReadOnlyList<ComunicadosEspeciaisReleaseItem> releaseItems,
        byte[] sourceHash,
        string templateId,
        CancellationToken ct)
    {
        var connectionString = _configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection nao configurada.");

        await using var cn = new SqlConnection(connectionString);
        await cn.OpenAsync(ct);
        var schema = await LoadSchemaFlagsAsync(cn, null, ct);

        long loteId;
        await using (var txLote = (SqlTransaction)await cn.BeginTransactionAsync(ct))
        {
            loteId = await cn.ExecuteScalarAsync<long>(new CommandDefinition(@"
INSERT INTO dbo.ComunicadoEspecial_Lote (FileName, FilePath, SourceHash, Tipo, ImportedAt)
OUTPUT INSERTED.LoteId
VALUES (@FileName, @FilePath, @Hash, @Tipo, SYSUTCDATETIME());",
                new
                {
                    FileName = ComunicadosEspeciaisRowHelpers.Trunc(draft.FileName, 260),
                    FilePath = ComunicadosEspeciaisRowHelpers.Trunc(draft.BlobPath, 500),
                    Hash = sourceHash,
                    Tipo = draft.Tipo
                },
                transaction: txLote,
                cancellationToken: ct));
            await txLote.CommitAsync(ct);
        }

        var generated = 0;
        var total = releaseItems.Count;
        try
        {
            foreach (var item in releaseItems)
            {
            ct.ThrowIfCancellationRequested();

            var contact = item.Contact;
            var email1 = ComunicadoEspecialContactSequence.NormalizeEmail(item.Email);
            var email2 = contact?.Email2;
            var email3 = contact?.Email3;
            var whatsapp1 = contact?.Whatsapp1;
            var whatsapp2 = contact?.Whatsapp2;

            var firstStep = ComunicadoEspecialContactSequence.GetFirstStep(email1, email2, email3, whatsapp1, whatsapp2)
                ?? throw new InvalidOperationException($"Registro {item.Codigo} sem contato valido.");

            var queueEmail = ComunicadoEspecialContactSequence.IsEmailStep(firstStep);
            var emailForJson = queueEmail
                ? ComunicadoEspecialContactSequence.GetValueAtStep(firstStep, email1, email2, email3, whatsapp1, whatsapp2)!
                : ComunicadoEspecialContactSequence.ArchivePlaceholderEmail(item.Codigo);

            var notificationJson = await BuildNotificationJsonAsync(item, templateId, emailForJson, ct);
            var stampBlobPath = ComunicadosEspeciaisStampPaths.PreStampBlobPath(loteId, item.Codigo, _stampBlobPrefix);
            await _blobService.UploadAsync(
                stampBlobPath,
                ComunicadosEspeciaisSendGridJsonBuilder.ToUtf8Bytes(notificationJson),
                ct);

            await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
            try
            {
                var registroId = await InsertRegistroAsync(
                    cn,
                    tx,
                    schema,
                    loteId,
                    item,
                    firstStep,
                    ComunicadoEspecialContactSequence.StatusPendingStamp,
                    contactSequenceStatus: null,
                    ct);

                await InsertPendingStampEventoAsync(
                    cn,
                    tx,
                    schema,
                    registroId,
                    item,
                    draft.BlobPath,
                    stampBlobPath,
                    releasedBy,
                    queueEmail,
                    ct);

                await tx.CommitAsync(ct);
            }
            catch
            {
                await tx.RollbackAsync(ct);
                throw;
            }

            generated++;
            if (generated % ProgressUpdateEvery == 0 || generated == total)
                await UpdateReleaseProgressAsync(draftId, generated, ct);
            }

            await MarkReleasedAsync(draftId, generated, loteId, ct);
            await TryDeleteDraftBlobAsync(draft.BlobPath, draft.DraftId, ct);

            var releaseFileName = ComunicadosEspeciaisRowHelpers.Trunc(draft.FileName, 260);
            var stampMessage = _releaseViaStampWorker
                ? $"Arquivo {releaseFileName} com {generated} registro(s) na fila de carimbo (SRV-101)."
                : $"Arquivo {releaseFileName} com {generated} registro(s), enviado com sucesso.";

            return (new ImportReleaseResult(loteId, generated, releaseFileName, stampMessage), Array.Empty<string>());
        }
        catch (Exception ex) when (generated > 0)
        {
            await MarkReleasedAsync(draftId, generated, loteId, ct);
            await TryDeleteDraftBlobAsync(draft.BlobPath, draft.DraftId, ct);
            var releaseFileName = ComunicadosEspeciaisRowHelpers.Trunc(draft.FileName, 260);
            return (new ImportReleaseResult(
                loteId,
                generated,
                releaseFileName,
                $"Arquivo {releaseFileName} com {generated} registro(s) na fila de carimbo; interrupcao depois: {FormatStorageError(ex)}"),
                Array.Empty<string>());
        }
    }

    private async Task<string> BuildNotificationJsonAsync(
        ComunicadosEspeciaisReleaseItem item,
        string templateId,
        string emailForJson,
        CancellationToken ct)
    {
        var emailHtml = ComunicadosEspeciaisHtmlImageInliner.PrepareHtmlForEmail(
            item.Html,
            _templatePublicBaseUrl);
        var pdfHtml = await ComunicadosEspeciaisHtmlImageInliner.PrepareHtmlForPdfAsync(
            item.Html,
            _webRoot,
            _configuration,
            ct);

        var notification = ComunicadosEspeciaisSendGridJsonBuilder.Create(
            templateId,
            item.Codigo,
            item.CodigoExibicao,
            emailForJson,
            item.NomeRemetente,
            item.RemetenteEmail,
            item.Subject,
            emailHtml,
            pdfHtml);

        return notification.ToJsonString();
    }

    private async Task<(IReadOnlyList<string> Errors, byte[]? SourceHash)> ValidateDraftForReleaseAsync(
        SqlConnection cn,
        DraftReleaseRow draft,
        bool allowDuplicateSourceHash,
        CancellationToken ct)
    {
        var errors = new List<string>();
        byte[] fileBytes;
        try
        {
            fileBytes = await LoadDraftBytesAsync(draft.DraftId, draft.BlobPath, ct);
        }
        catch (Exception ex)
        {
            errors.Add(FormatStorageError(ex));
            return (errors, null);
        }

        var sheetKey = ComunicadosEspeciaisImportValidator.SheetReadKey(draft.Tipo);
        var rows = ComunicadosEspeciaisXlsxReader.ReadSheet(fileBytes, sheetKey);
        if (rows.Count == 0)
            errors.Add("Planilha sem linhas de dados.");

        var sourceHash = draft.FileHash is { Length: > 0 }
            ? draft.FileHash
            : System.Security.Cryptography.SHA256.HashData(fileBytes);

        var allowDuplicate = allowDuplicateSourceHash
            || _configuration.GetValue("ComunicadosEspeciaisImport:AllowDuplicateSourceHash", false);

        if (!allowDuplicate && await ExistsLoteByHashAsync(cn, sourceHash, ct))
        {
            errors.Add(
                "Este arquivo ja foi importado anteriormente (hash duplicado). " +
                "Marque a opcao de reenvio ou altere o conteudo da planilha.");
        }

        return (errors, sourceHash);
    }

    private async Task UpdateReleaseProgressAsync(Guid draftId, int processed, CancellationToken ct)
    {
        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
            return;

        try
        {
            await using var cn = new SqlConnection(connectionString);
            await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_ImportDraft
   SET ReleaseProcessed = @Processed
 WHERE DraftId = @DraftId AND Status IN (N'Releasing', N'ReleaseProcessing');",
                new { DraftId = draftId, Processed = processed },
                cancellationToken: ct));
        }
        catch
        {
            // progresso e best-effort
        }
    }

    private async Task MarkReleaseFailedAsync(Guid draftId, string error, CancellationToken ct)
    {
        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
            return;

        try
        {
            await using var cn = new SqlConnection(connectionString);
            await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_ImportDraft
   SET Status = 'ReleaseFailed',
       ReleaseCompletedAt = SYSUTCDATETIME(),
       ReleaseError = @Error
 WHERE DraftId = @DraftId
   AND Status IN (N'Releasing', N'ReleaseProcessing')
   AND ReleaseLoteId IS NULL;",
                new { DraftId = draftId, Error = ComunicadosEspeciaisRowHelpers.Trunc(error, 4000) },
                cancellationToken: ct));
        }
        catch
        {
            // best effort
        }
    }

    private async Task MarkReleasedAsync(Guid draftId, int processed, long loteId, CancellationToken ct)
    {
        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
            return;

        await using var cn = new SqlConnection(connectionString);
        await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_ImportDraft
   SET Status = 'Released',
       ReleaseCompletedAt = SYSUTCDATETIME(),
       ReleaseProcessed = @Processed,
       ReleaseLoteId = @LoteId,
       ReleaseError = NULL
 WHERE DraftId = @DraftId AND Status IN (N'Releasing', N'ReleaseProcessing', N'ReleaseFailed');",
            new { DraftId = draftId, Processed = processed, LoteId = loteId },
            cancellationToken: ct));
    }

    private async Task TryDeleteDraftBlobAsync(string blobPath, Guid draftId, CancellationToken ct)
    {
        try
        {
            await _blobService.DeleteIfExistsAsync(blobPath, ct);
        }
        catch
        {
            // best effort
        }

        ComunicadosEspeciaisDraftLocalCache.Delete(_contentRoot, draftId);
    }

    private static async Task<bool> ExistsLoteByHashAsync(SqlConnection cn, byte[] hash, CancellationToken ct)
    {
        var exists = await cn.ExecuteScalarAsync<int?>(new CommandDefinition(@"
SELECT TOP 1 1
FROM dbo.ComunicadoEspecial_Lote WITH (NOLOCK)
WHERE SourceHash = @hash;",
            new { hash },
            cancellationToken: ct));
        return exists.HasValue;
    }

    private sealed class ReleaseSchemaFlags
    {
        public bool RegistroXId { get; init; }
        public bool RegistroSequence { get; init; }
        public bool RegistroTipoProduto { get; init; }
        public bool EventoProvider { get; init; }
    }

    private static async Task<ReleaseSchemaFlags> LoadSchemaFlagsAsync(
        SqlConnection cn,
        SqlTransaction? tx,
        CancellationToken ct)
    {
        return new ReleaseSchemaFlags
        {
            RegistroXId = await ColumnExistsAsync(cn, tx, "ComunicadoEspecial_Registro", "XIdMessage", ct),
            RegistroSequence = await ColumnExistsAsync(cn, tx, "ComunicadoEspecial_Registro", "ContactSequenceStatus", ct),
            RegistroTipoProduto = await ColumnExistsAsync(cn, tx, "ComunicadoEspecial_Registro", "TipoProduto", ct),
            EventoProvider = await ColumnExistsAsync(cn, tx, "ComunicadoEspecial_Evento", "ProviderId", ct)
        };
    }

    private async Task<long> InsertRegistroAsync(
        SqlConnection cn,
        SqlTransaction tx,
        ReleaseSchemaFlags schema,
        long loteId,
        ComunicadosEspeciaisReleaseItem item,
        byte firstStep,
        string initialStatus,
        string? contactSequenceStatus,
        CancellationToken ct)
    {
        var hasXId = schema.RegistroXId;
        var hasSequence = schema.RegistroSequence;
        var hasTipoProduto = schema.RegistroTipoProduto;
        var contact = item.Contact;
        var tipoProdutoCol = hasTipoProduto ? ", TipoProduto" : "";
        var tipoProdutoVal = hasTipoProduto ? ", @TipoProduto" : "";

        if (hasSequence && contact is not null)
        {
            var sqlSequence = hasXId
                ? $@"
INSERT INTO dbo.ComunicadoEspecial_Registro
(LoteId, Codigo, NomeOperadora, NomeEmpresa, Cnpj, DataRef, Email, Email2, Email3,
 Whatsapp1, Whatsapp2, Logradouro, Numero, Bairro, Cidade, Uf, Cep{tipoProdutoCol},
 Status, Attempts, SentAt, XIdMessage, CurrentContactStep, ContactSequenceStatus)
OUTPUT INSERTED.RegistroId
VALUES
(@LoteId, @Codigo, @NomeOperadora, @NomeEmpresa, @Cnpj, @DataRef, @Email, @Email2, @Email3,
 @Whatsapp1, @Whatsapp2, @Logradouro, @Numero, @Bairro, @Cidade, @Uf, @Cep{tipoProdutoVal},
 @Status, @Attempts, NULL, @XIdMessage, @CurrentContactStep, @ContactSequenceStatus);"
                : $@"
INSERT INTO dbo.ComunicadoEspecial_Registro
(LoteId, Codigo, NomeOperadora, NomeEmpresa, Cnpj, DataRef, Email, Email2, Email3,
 Whatsapp1, Whatsapp2, Logradouro, Numero, Bairro, Cidade, Uf, Cep{tipoProdutoCol},
 Status, Attempts, SentAt, CurrentContactStep, ContactSequenceStatus)
OUTPUT INSERTED.RegistroId
VALUES
(@LoteId, @Codigo, @NomeOperadora, @NomeEmpresa, @Cnpj, @DataRef, @Email, @Email2, @Email3,
 @Whatsapp1, @Whatsapp2, @Logradouro, @Numero, @Bairro, @Cidade, @Uf, @Cep{tipoProdutoVal},
 @Status, @Attempts, NULL, @CurrentContactStep, @ContactSequenceStatus);";

            var parameters = BuildRegistroParams(loteId, item, contact, hasXId, hasTipoProduto);
            parameters["Status"] = initialStatus;
            parameters["Attempts"] = ComunicadoEspecialContactSequence.IsEmailStep(firstStep) && contactSequenceStatus is not null ? 1 : 0;
            parameters["CurrentContactStep"] = firstStep;
            parameters["ContactSequenceStatus"] = contactSequenceStatus;

            return await cn.ExecuteScalarAsync<long>(new CommandDefinition(sqlSequence,
                parameters,
                transaction: tx,
                cancellationToken: ct));
        }

        var sqlLegacy = hasXId
            ? $@"
INSERT INTO dbo.ComunicadoEspecial_Registro
(LoteId, Codigo, NomeOperadora, NomeEmpresa, Cnpj, DataRef, Email{tipoProdutoCol}, Status, Attempts, SentAt, XIdMessage)
OUTPUT INSERTED.RegistroId
VALUES
(@LoteId, @Codigo, @NomeOperadora, @NomeEmpresa, @Cnpj, @DataRef, @Email{tipoProdutoVal}, 'Pending', 0, NULL, @XIdMessage);"
            : $@"
INSERT INTO dbo.ComunicadoEspecial_Registro
(LoteId, Codigo, NomeOperadora, NomeEmpresa, Cnpj, DataRef, Email{tipoProdutoCol}, Status, Attempts, SentAt)
OUTPUT INSERTED.RegistroId
VALUES
(@LoteId, @Codigo, @NomeOperadora, @NomeEmpresa, @Cnpj, @DataRef, @Email{tipoProdutoVal}, 'Pending', 0, NULL);";

        return await cn.ExecuteScalarAsync<long>(new CommandDefinition(sqlLegacy,
            BuildRegistroParams(loteId, item, contact, hasXId, hasTipoProduto),
            transaction: tx,
            cancellationToken: ct));
    }

    private Dictionary<string, object?> BuildRegistroParams(
        long loteId,
        ComunicadosEspeciaisReleaseItem item,
        ComunicadosEspeciaisContactInfo? contact,
        bool includeXId,
        bool includeTipoProduto)
    {
        var baseParams = new Dictionary<string, object?>
        {
            ["LoteId"] = loteId,
            ["Codigo"] = ComunicadosEspeciaisRowHelpers.Trunc(item.Codigo, 32),
            ["NomeOperadora"] = ComunicadosEspeciaisRowHelpers.Trunc(item.NomeRemetente, 200),
            ["NomeEmpresa"] = ComunicadosEspeciaisRowHelpers.Trunc(item.NomeEmpresa, 250),
            ["Cnpj"] = string.IsNullOrWhiteSpace(item.Cnpj)
                ? null
                : ComunicadosEspeciaisRowHelpers.Trunc(ComunicadosEspeciaisRowHelpers.OnlyDigits(item.Cnpj), 14),
            ["DataRef"] = item.DataRef?.Date,
            ["Email"] = ComunicadosEspeciaisRowHelpers.Trunc(item.Email, 320),
            ["Email2"] = ComunicadosEspeciaisRowHelpers.Trunc(contact?.Email2, 320),
            ["Email3"] = ComunicadosEspeciaisRowHelpers.Trunc(contact?.Email3, 320),
            ["Whatsapp1"] = ComunicadosEspeciaisRowHelpers.Trunc(contact?.Whatsapp1, 20),
            ["Whatsapp2"] = ComunicadosEspeciaisRowHelpers.Trunc(contact?.Whatsapp2, 20),
            ["Logradouro"] = ComunicadosEspeciaisRowHelpers.Trunc(contact?.Logradouro, 200),
            ["Numero"] = ComunicadosEspeciaisRowHelpers.Trunc(contact?.Numero, 20),
            ["Bairro"] = ComunicadosEspeciaisRowHelpers.Trunc(contact?.Bairro, 100),
            ["Cidade"] = ComunicadosEspeciaisRowHelpers.Trunc(contact?.Cidade, 100),
            ["Uf"] = ComunicadosEspeciaisRowHelpers.Trunc(contact?.Uf, 2),
            ["Cep"] = ComunicadosEspeciaisRowHelpers.Trunc(contact?.Cep, 10)
        };

        if (includeTipoProduto)
            baseParams["TipoProduto"] = ComunicadosEspeciaisRowHelpers.Trunc(item.Tipo, 20);

        if (includeXId)
            baseParams["XIdMessage"] = item.Codigo;

        return baseParams;
    }

    private static async Task InsertPendingStampEventoAsync(
        SqlConnection cn,
        SqlTransaction tx,
        ReleaseSchemaFlags schema,
        long registroId,
        ComunicadosEspeciaisReleaseItem item,
        string sourceBlobPath,
        string stampBlobPath,
        string releasedBy,
        bool queuedEmail,
        CancellationToken ct)
    {
        var hasProvider = schema.EventoProvider;
        var rawJson = JsonSerializer.Serialize(new
        {
            tipo = item.Tipo,
            sourceBlobPath,
            stampBlobPath,
            releasedBy,
            queuedEmail,
            enqueuedAt = DateTime.UtcNow
        });

        var sql = hasProvider
            ? @"INSERT INTO dbo.ComunicadoEspecial_Evento (RegistroId, EventType, EventAt, ProviderId, RawJson)
VALUES (@RegistroId, @EventType, @EventAt, @ProviderId, @RawJson);"
            : @"INSERT INTO dbo.ComunicadoEspecial_Evento (RegistroId, EventType, EventAt, RawJson)
VALUES (@RegistroId, @EventType, @EventAt, @RawJson);";

        await cn.ExecuteAsync(new CommandDefinition(sql,
            new
            {
                RegistroId = registroId,
                EventType = "pending_stamp",
                EventAt = DateTime.UtcNow,
                ProviderId = item.Codigo,
                RawJson = rawJson
            },
            transaction: tx,
            cancellationToken: ct));
    }

    private static async Task InsertEventoAsync(
        SqlConnection cn,
        SqlTransaction tx,
        ReleaseSchemaFlags schema,
        long registroId,
        ComunicadosEspeciaisReleaseItem item,
        string sourceBlobPath,
        string? queueBlobPath,
        string joinPath,
        string releasedBy,
        bool queuedEmail,
        CancellationToken ct)
    {
        var hasProvider = schema.EventoProvider;
        var rawJson = JsonSerializer.Serialize(new
        {
            tipo = item.Tipo,
            sourceBlobPath,
            queueBlobPath,
            joinPath,
            releasedBy,
            queuedEmail,
            releasedAt = DateTime.UtcNow
        });

        var sql = hasProvider
            ? @"INSERT INTO dbo.ComunicadoEspecial_Evento (RegistroId, EventType, EventAt, ProviderId, RawJson)
VALUES (@RegistroId, @EventType, @EventAt, @ProviderId, @RawJson);"
            : @"INSERT INTO dbo.ComunicadoEspecial_Evento (RegistroId, EventType, EventAt, RawJson)
VALUES (@RegistroId, @EventType, @EventAt, @RawJson);";

        await cn.ExecuteAsync(new CommandDefinition(sql,
            new
            {
                RegistroId = registroId,
                EventType = "generated",
                EventAt = DateTime.UtcNow,
                ProviderId = item.Codigo,
                RawJson = rawJson
            },
            transaction: tx,
            cancellationToken: ct));
    }

    private static async Task<bool> ColumnExistsAsync(
        SqlConnection cn,
        SqlTransaction? tx,
        string table,
        string column,
        CancellationToken ct)
    {
        var exists = await cn.ExecuteScalarAsync<int?>(new CommandDefinition(@"
SELECT TOP 1 1
FROM INFORMATION_SCHEMA.COLUMNS
WHERE TABLE_SCHEMA = 'dbo'
  AND TABLE_NAME = @table
  AND COLUMN_NAME = @column;",
            new { table, column },
            transaction: tx,
            cancellationToken: ct));
        return exists.HasValue;
    }

    private sealed class DraftReleaseRow
    {
        public Guid DraftId { get; init; }
        public string Tipo { get; init; } = "";
        public string FileName { get; init; } = "";
        public string BlobPath { get; init; } = "";
        public string Status { get; init; } = "";
        public int TotalRows { get; init; }
        public byte[]? FileHash { get; init; }
        public string? ReleaseRequestedBy { get; init; }
        public bool? ReleaseAllowDuplicate { get; init; }
        public bool? ReleaseEmailOnly { get; init; }
        public long? ReleaseLoteId { get; init; }
        public string? ReleaseError { get; init; }
        public bool? UsaTimestamp { get; init; }
    }
}
