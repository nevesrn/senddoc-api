using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using SendDoc.Api.Services;
using SendDoc.Api.Services.ComunicadosEspeciaisSequence;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

public sealed class ComunicadosEspeciaisImportReleaseService
{
    private readonly IConfiguration _configuration;
    private readonly IAzureBlobService _blobService;
    private readonly ComunicadosEspeciaisBatchRenderer _batchRenderer;
    private readonly ComunicadosEspeciaisSerproStamper _stamper;
    private readonly ComunicadosEspeciaisEmailQueuePublisher _queuePublisher;
    private readonly ComunicadosEspeciaisNdiSpOptions _ndi;
    private readonly string _joinBlobPrefix;
    private readonly string _blobPrefix;
    private readonly string _templatePublicBaseUrl;
    private readonly string _webRoot;

    public ComunicadosEspeciaisImportReleaseService(
        IConfiguration configuration,
        IAzureBlobService blobService,
        ComunicadosEspeciaisBatchRenderer batchRenderer,
        ComunicadosEspeciaisSerproStamper stamper,
        ComunicadosEspeciaisEmailQueuePublisher queuePublisher,
        IWebHostEnvironment env)
    {
        _configuration = configuration;
        _blobService = blobService;
        _batchRenderer = batchRenderer;
        _stamper = stamper;
        _queuePublisher = queuePublisher;
        _webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
        _ndi = ComunicadosEspeciaisNdiSpOptions.From(configuration.GetSection("NdiSp"));
        _templatePublicBaseUrl = ComunicadosEspeciaisTemplateUrls.ResolvePublicBaseUrl(configuration);
        _joinBlobPrefix = configuration.GetSection("ComunicadosEspeciaisImport:JoinBlobPrefix").Value?.Trim().Trim('/')
            ?? "COMUNICADOS";
        _blobPrefix = configuration.GetSection("ComunicadosEspeciaisImport:BlobPrefix").Value?.Trim().Trim('/')
            ?? "COMUNICADOS/IMPORT/DRAFT";
    }

    public async Task<(ImportReleaseResult? Result, IReadOnlyList<string> Errors)> ReleaseDraftAsync(
        Guid draftId,
        string releasedBy,
        bool allowDuplicateSourceHash,
        CancellationToken ct)
    {
        var errors = new List<string>();
        var templateId = _configuration.GetSection("SendGrid:TemplateId").Value;
        if (string.IsNullOrWhiteSpace(templateId))
        {
            errors.Add("Configure SendGrid:TemplateId para liberar envio.");
            return (null, errors);
        }

        if (!_stamper.IsConfigured)
        {
            errors.Add(
                "Serpro nao configurado. Preencha Serpro:BasicAuth, Serpro:CertPath e Serpro:CertPassword " +
                "(ou SERPRO_BASIC_AUTH, TIMESTAMP_CERT_PATH, TIMESTAMP_CERT_PASSWORD) e confirme que o .pfx existe no servidor.");
            return (null, errors);
        }

        if (!_queuePublisher.IsConfigured)
        {
            errors.Add("Configure AzureStorage:ConnectionString para liberar envio.");
            return (null, errors);
        }

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            errors.Add("ConnectionStrings:DefaultConnection nao configurada.");
            return (null, errors);
        }

        await using var cn = new SqlConnection(connectionString);
        var draft = await cn.QueryFirstOrDefaultAsync<DraftReleaseRow>(new CommandDefinition(@"
SELECT DraftId, Tipo, FileName, BlobPath, [RowCount] AS TotalRows, FileHash
FROM dbo.ComunicadoEspecial_ImportDraft
WHERE DraftId = @DraftId AND Status = 'Draft';",
            new { DraftId = draftId },
            cancellationToken: ct));

        if (draft is null)
        {
            errors.Add("Rascunho nao encontrado ou ja liberado.");
            return (null, errors);
        }

        await using var stream = await _blobService.TryDownloadAsync(draft.BlobPath, ct);
        if (stream is null)
        {
            errors.Add("Arquivo do rascunho nao encontrado no storage.");
            return (null, errors);
        }

        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct);
        var fileBytes = ms.ToArray();
        if (draft.FileHash is { Length: > 0 })
        {
            var currentHash = System.Security.Cryptography.SHA256.HashData(fileBytes);
            if (!currentHash.AsSpan().SequenceEqual(draft.FileHash))
            {
                errors.Add("Arquivo do rascunho foi alterado no storage.");
                return (null, errors);
            }
        }

        var sheetKey = ComunicadosEspeciaisImportValidator.SheetReadKey(draft.Tipo);
        var rows = ComunicadosEspeciaisXlsxReader.ReadSheet(fileBytes, sheetKey);
        if (rows.Count == 0)
        {
            errors.Add("Planilha sem linhas de dados.");
            return (null, errors);
        }

        var releaseItems = await _batchRenderer.BuildReleaseItemsAsync(draft.Tipo, rows, ct);
        if (releaseItems.Count == 0)
        {
            errors.Add("Nenhum registro valido com contato (e-mail ou WhatsApp) encontrado na planilha.");
            return (null, errors);
        }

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
            return (null, errors);
        }

        await cn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        long loteId;
        var generated = 0;

        try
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
                transaction: tx,
                cancellationToken: ct));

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
                var stamped = await _stamper.StampAsync(notificationJson, ct);
                var stampedBytes = ComunicadosEspeciaisSendGridJsonBuilder.ToUtf8Bytes(stamped.UpdatedJson);

                string? queueBlobPath = null;
                if (queueEmail)
                    queueBlobPath = await _queuePublisher.PublishAsync(stampedBytes, item.Codigo, ct);

                var joinJson = ComunicadosEspeciaisSendGridJsonBuilder.BuildJoinJson(
                    item.Codigo,
                    item.Tipo,
                    stamped.UpdatedJson,
                    stamped.StampJson);
                var joinPath = $"{_joinBlobPrefix}/{item.Codigo}.json";
                await _blobService.UploadAsync(joinPath, ComunicadosEspeciaisSendGridJsonBuilder.ToUtf8Bytes(joinJson), ct);

                var initialStatus = queueEmail ? "Pending" : ComunicadoEspecialContactSequence.StatusWhatsAppReady;
                var registroId = await InsertRegistroAsync(cn, tx, loteId, item, firstStep, initialStatus, ct);
                await InsertEventoAsync(cn, tx, registroId, item, draft.BlobPath, queueBlobPath, joinPath, releasedBy, queueEmail, ct);
                generated++;
            }

            await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_ImportDraft
   SET Status = 'Released'
 WHERE DraftId = @DraftId;",
                new { DraftId = draftId },
                transaction: tx,
                cancellationToken: ct));

            await tx.CommitAsync(ct);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            errors.Add("Falha ao liberar envio: " + ex.Message);
            return (null, errors);
        }

        try
        {
            await _blobService.DeleteIfExistsAsync(draft.BlobPath, ct);
        }
        catch
        {
            // best effort
        }

        var releaseFileName = ComunicadosEspeciaisRowHelpers.Trunc(draft.FileName, 260);
        return (new ImportReleaseResult(
            loteId,
            generated,
            releaseFileName,
            $"Arquivo {releaseFileName} com {generated} registro(s), enviado com sucesso."),
            Array.Empty<string>());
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

    private async Task<long> InsertRegistroAsync(
        SqlConnection cn,
        SqlTransaction tx,
        long loteId,
        ComunicadosEspeciaisReleaseItem item,
        byte firstStep,
        string initialStatus,
        CancellationToken ct)
    {
        var hasXId = await ColumnExistsAsync(cn, tx, "ComunicadoEspecial_Registro", "XIdMessage", ct);
        var hasSequence = await ColumnExistsAsync(cn, tx, "ComunicadoEspecial_Registro", "ContactSequenceStatus", ct);
        var hasTipoProduto = await ColumnExistsAsync(cn, tx, "ComunicadoEspecial_Registro", "TipoProduto", ct);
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
            parameters["Attempts"] = ComunicadoEspecialContactSequence.IsEmailStep(firstStep) ? 1 : 0;
            parameters["CurrentContactStep"] = firstStep;
            parameters["ContactSequenceStatus"] = ComunicadoEspecialContactSequence.SequenceActive;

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

    private static async Task InsertEventoAsync(
        SqlConnection cn,
        SqlTransaction tx,
        long registroId,
        ComunicadosEspeciaisReleaseItem item,
        string sourceBlobPath,
        string? queueBlobPath,
        string joinPath,
        string releasedBy,
        bool queuedEmail,
        CancellationToken ct)
    {
        var hasProvider = await ColumnExistsAsync(cn, tx, "ComunicadoEspecial_Evento", "ProviderId", ct);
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
        SqlTransaction tx,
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
        public int TotalRows { get; init; }
        public byte[]? FileHash { get; init; }
    }
}
