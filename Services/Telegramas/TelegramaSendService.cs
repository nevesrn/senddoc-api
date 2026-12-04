using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using SendDoc.Api.Services;
using SendDoc.Api.Services.ComunicadosEspeciaisImport;
using SendDoc.Api.Services.ComunicadosEspeciaisSequence;

namespace SendDoc.Api.Services.Telegramas;

public sealed class TelegramaSendService
{
    private readonly IConfiguration _configuration;
    private readonly IAzureBlobService _blobService;
    private readonly ITelegramaTemplateService _templates;
    private readonly ComunicadosEspeciaisSerproStamper _stamper;
    private readonly ComunicadosEspeciaisEmailQueuePublisher _queuePublisher;
    private readonly ComunicadosEspeciaisNdiSpOptions _ndi;
    private readonly string _connectionString;
    private readonly string _webRoot;
    private readonly string _joinBlobPrefix;
    private readonly string _draftPrefix;
    private readonly string _templatePublicBaseUrl;
    private readonly string _fromEmail;
    private readonly string _fromName;

    public TelegramaSendService(
        IConfiguration configuration,
        IAzureBlobService blobService,
        ITelegramaTemplateService templates,
        ComunicadosEspeciaisSerproStamper stamper,
        ComunicadosEspeciaisEmailQueuePublisher queuePublisher,
        IWebHostEnvironment env)
    {
        _configuration = configuration;
        _blobService = blobService;
        _templates = templates;
        _stamper = stamper;
        _queuePublisher = queuePublisher;
        _ndi = ComunicadosEspeciaisNdiSpOptions.From(configuration.GetSection("NdiSp"));
        _connectionString = configuration.GetConnectionString("DefaultConnection") ?? "";
        _webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
        var section = configuration.GetSection("Telegrama");
        _joinBlobPrefix = (section["JoinBlobPrefix"] ?? "TELEGRAMAS").Trim().Trim('/');
        _draftPrefix = (section["BlobPrefix"] ?? "TELEGRAMAS/IMPORT/DRAFT").Trim().Trim('/');
        _templatePublicBaseUrl = ComunicadosEspeciaisTemplateUrls.ResolvePublicBaseUrl(configuration);
        _fromEmail = ResolveFromEmail(section["FromEmail"], _ndi.RemetenteComunicado);
        _fromName = FirstNonEmpty(section["FromName"], "Global Printer");
    }

    public async Task<TelegramaSendResult> SendAvulsoAsync(TelegramaAvulsoRequest request, string user, CancellationToken ct)
    {
        EnsureReady();

        var email = (request.Email ?? "").Trim();
        if (string.IsNullOrWhiteSpace(email) && string.IsNullOrWhiteSpace(request.Whatsapp1))
            throw new InvalidOperationException("Informe e-mail ou WhatsApp.");

        string htmlBody;
        string? subject;
        Guid? templateId = request.TemplateId;
        IReadOnlyList<ComunicadoEspecialTemplateVariableDto> variables = Array.Empty<ComunicadoEspecialTemplateVariableDto>();

        if (templateId.HasValue)
        {
            var tpl = await _templates.GetAsync(templateId.Value, ct)
                ?? throw new InvalidOperationException("Template nao encontrado.");
            htmlBody = tpl.HtmlBody;
            subject = string.IsNullOrWhiteSpace(request.Subject) ? tpl.Subject : request.Subject;
            variables = tpl.Variables;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(request.HtmlBody))
                throw new InvalidOperationException("Informe o HTML da carta ou escolha um template.");
            htmlBody = request.HtmlBody;
            subject = request.Subject;
        }

        var values = request.Values is { Count: > 0 }
            ? new Dictionary<string, string>(request.Values, StringComparer.OrdinalIgnoreCase)
            : ComunicadosEspeciaisVariableResolver.Resolve(variables, null, _ndi);

        if (!string.IsNullOrWhiteSpace(request.Nome) && !values.ContainsKey("nome"))
            values["nome"] = request.Nome.Trim();

        var rendered = ComunicadosEspeciaisTemplateHtml.Render(htmlBody, values);
        var codigo = NewCodigo();
        var firstStep = ComunicadoEspecialContactSequence.GetFirstStep(
            email, request.Email2, request.Email3, request.Whatsapp1, request.Whatsapp2)
            ?? throw new InvalidOperationException("Nenhum contato valido.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);

        var loteId = await cn.ExecuteScalarAsync<long>(new CommandDefinition(@"
INSERT INTO dbo.Telegrama_Lote (Origem, FileName, ImportedBy)
OUTPUT INSERTED.LoteId
VALUES ('avulso', @FileName, @ImportedBy);",
            new { FileName = "carta-avulsa", ImportedBy = user },
            transaction: tx,
            cancellationToken: ct));

        var (registroId, cartaId, status) = await PersistAndDispatchAsync(
            cn, tx, loteId, templateId, "avulso", codigo, rendered, subject,
            request.Nome, email, request.Email2, request.Email3, request.Whatsapp1, request.Whatsapp2,
            firstStep, user, ct);

        await tx.CommitAsync(ct);
        return new TelegramaSendResult(loteId, registroId, cartaId, codigo, status, "Telegrama enviado para a fila.");
    }

    public async Task<TelegramaImportResult> ImportDraftAsync(
        Guid? templateId,
        string tipo,
        string fileName,
        byte[] fileBytes,
        string user,
        CancellationToken ct)
    {
        if (fileBytes.Length == 0)
            throw new InvalidOperationException("Arquivo vazio.");

        var rows = ComunicadosEspeciaisXlsxReader.ReadSheet(fileBytes, "TELEGRAMA");
        if (rows.Count == 0)
            throw new InvalidOperationException("Planilha sem linhas de dados.");

        var apelido = ComunicadosEspeciaisTemplateApelido.NormalizeApelido(tipo) ?? "TELEGRAMA";
        var draftId = Guid.NewGuid();
        var blobPath = $"{_draftPrefix}/{draftId:N}.xlsx";
        await _blobService.UploadAsync(blobPath, fileBytes, ct);

        await using var cn = new SqlConnection(_connectionString);
        await cn.ExecuteAsync(new CommandDefinition(@"
INSERT INTO dbo.Telegrama_ImportDraft
    (DraftId, TemplateId, Tipo, FileName, BlobPath, Status, [RowCount], ImportedBy, FileHash)
VALUES
    (@DraftId, @TemplateId, @Tipo, @FileName, @BlobPath, 'Draft', @RowCount, @ImportedBy, @FileHash);",
            new
            {
                DraftId = draftId,
                TemplateId = templateId,
                Tipo = apelido,
                FileName = Trunc(fileName, 260),
                BlobPath = blobPath,
                RowCount = rows.Count,
                ImportedBy = user,
                FileHash = SHA256.HashData(fileBytes)
            },
            cancellationToken: ct));

        return new TelegramaImportResult(draftId, apelido, fileName, rows.Count, "Draft");
    }

    public async Task<TelegramaReleaseResult> ReleaseDraftAsync(Guid draftId, string user, CancellationToken ct)
    {
        EnsureReady();

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);

        var draft = await cn.QueryFirstOrDefaultAsync<DraftRow>(new CommandDefinition(@"
SELECT DraftId, TemplateId, Tipo, FileName, BlobPath, [RowCount] AS TotalRows, FileHash
FROM dbo.Telegrama_ImportDraft
WHERE DraftId = @DraftId AND Status = 'Draft';",
            new { DraftId = draftId },
            cancellationToken: ct));
        if (draft is null)
            throw new InvalidOperationException("Rascunho nao encontrado ou ja liberado.");

        await using var stream = await _blobService.TryDownloadAsync(draft.BlobPath, ct);
        if (stream is null)
            throw new InvalidOperationException("Arquivo do rascunho nao encontrado no storage.");

        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct);
        var fileBytes = ms.ToArray();
        var rows = ComunicadosEspeciaisXlsxReader.ReadSheet(fileBytes, "TELEGRAMA");
        if (rows.Count == 0)
            throw new InvalidOperationException("Planilha sem linhas de dados.");

        ComunicadoEspecialTemplateDto? tpl = null;
        if (draft.TemplateId.HasValue)
        {
            tpl = await _templates.GetAsync(draft.TemplateId.Value, ct)
                ?? throw new InvalidOperationException("Template do rascunho nao encontrado.");
        }
        else
        {
            var list = await _templates.ListAsync(draft.Tipo, ct);
            var active = list.FirstOrDefault(t => t.IsActive);
            if (active is null)
                throw new InvalidOperationException("Nenhum template ativo para o apelido " + draft.Tipo);
            tpl = await _templates.GetAsync(active.TemplateId, ct)
                ?? throw new InvalidOperationException("Template ativo nao encontrado.");
        }

        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        var loteId = await cn.ExecuteScalarAsync<long>(new CommandDefinition(@"
INSERT INTO dbo.Telegrama_Lote (Origem, FileName, FilePath, SourceHash, ImportedBy)
OUTPUT INSERTED.LoteId
VALUES ('lote', @FileName, @FilePath, @SourceHash, @ImportedBy);",
            new
            {
                FileName = Trunc(draft.FileName, 260),
                FilePath = Trunc(draft.BlobPath, 500),
                SourceHash = draft.FileHash,
                ImportedBy = user
            },
            transaction: tx,
            cancellationToken: ct));

        var generated = 0;
        foreach (var row in rows)
        {
            var emails = ComunicadosEspeciaisRowHelpers.OrderedImportEmails(row);
            var contact = ComunicadosEspeciaisRowHelpers.ExtractContactInfo(row);
            var email1 = emails.Count > 0 ? emails[0] : "";
            var whatsapp1 = contact.Whatsapp1;
            if (string.IsNullOrWhiteSpace(whatsapp1))
                whatsapp1 = ComunicadosEspeciaisRowHelpers.Trunc(
                    ComunicadosEspeciaisRowHelpers.OnlyDigits(
                        ComunicadosEspeciaisRowHelpers.SheetValue(row, -1, "WHATSAPP")), 20);

            var firstStep = ComunicadoEspecialContactSequence.GetFirstStep(
                email1, contact.Email2, contact.Email3, whatsapp1, contact.Whatsapp2);
            if (firstStep is null)
                continue;

            var values = ComunicadosEspeciaisVariableResolver.Resolve(tpl.Variables, row, _ndi);
            var nome = ComunicadosEspeciaisRowHelpers.SheetValue(row, -1, "NOME", "NOMEDESTINATARIO", "RAZAOSOCIAL");
            if (!string.IsNullOrWhiteSpace(nome) && !values.ContainsKey("nome"))
                values["nome"] = nome;

            var rendered = ComunicadosEspeciaisTemplateHtml.Render(tpl.HtmlBody, values);
            var codigo = NewCodigo();
            await PersistAndDispatchAsync(
                cn, tx, loteId, tpl.TemplateId, "lote", codigo, rendered, tpl.Subject,
                nome, email1, contact.Email2, contact.Email3, whatsapp1, contact.Whatsapp2,
                firstStep.Value, user, ct);
            generated++;
        }

        if (generated == 0)
        {
            await tx.RollbackAsync(ct);
            throw new InvalidOperationException("Nenhuma linha com e-mail ou WhatsApp valido.");
        }

        await cn.ExecuteAsync(new CommandDefinition(
            "UPDATE dbo.Telegrama_ImportDraft SET Status = 'Released' WHERE DraftId = @DraftId;",
            new { DraftId = draftId },
            transaction: tx,
            cancellationToken: ct));

        await tx.CommitAsync(ct);

        try { await _blobService.DeleteIfExistsAsync(draft.BlobPath, ct); }
        catch { /* best effort */ }

        return new TelegramaReleaseResult(loteId, generated, draft.FileName, $"Arquivo {draft.FileName} com {generated} telegrama(s), enviado com sucesso.");
    }

    public async Task CancelDraftAsync(Guid draftId, CancellationToken ct)
    {
        await using var cn = new SqlConnection(_connectionString);
        var path = await cn.QueryFirstOrDefaultAsync<string?>(new CommandDefinition(
            "SELECT BlobPath FROM dbo.Telegrama_ImportDraft WHERE DraftId = @DraftId AND Status = 'Draft';",
            new { DraftId = draftId },
            cancellationToken: ct));
        if (path is null)
            return;

        await cn.ExecuteAsync(new CommandDefinition(
            "UPDATE dbo.Telegrama_ImportDraft SET Status = 'Cancelled' WHERE DraftId = @DraftId;",
            new { DraftId = draftId },
            cancellationToken: ct));
        try { await _blobService.DeleteIfExistsAsync(path, ct); }
        catch { /* best effort */ }
    }

    public async Task<(IReadOnlyList<TelegramaListItem> Items, int Total)> ListAsync(
        string? q, int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 5, 100);
        var offset = (page - 1) * pageSize;
        var like = string.IsNullOrWhiteSpace(q) ? null : "%" + q.Trim() + "%";

        await using var cn = new SqlConnection(_connectionString);
        var total = await cn.ExecuteScalarAsync<int>(new CommandDefinition(@"
SELECT COUNT(1)
FROM dbo.Telegrama_Registro r
WHERE (@Q IS NULL
    OR r.Codigo LIKE @Q
    OR r.Email LIKE @Q
    OR r.NomeDestinatario LIKE @Q);",
            new { Q = like },
            cancellationToken: ct));

        var rows = await cn.QueryAsync<TelegramaListItem>(new CommandDefinition(@"
SELECT r.RegistroId, r.CartaId, r.Codigo, r.NomeDestinatario, r.Email, r.Whatsapp1, r.Status,
       l.Origem, l.FileName, r.CreatedAt, w.ConsentStatus,
       e.Status AS FilaStatus, e.SentAt AS FilaSentAt, e.LastError AS FilaError
FROM dbo.Telegrama_Registro r
INNER JOIN dbo.Telegrama_Lote l ON l.LoteId = r.LoteId
LEFT JOIN dbo.Telegrama_WhatsAppFluxo w ON w.RegistroId = r.RegistroId
OUTER APPLY (
    SELECT TOP 1 Status, SentAt, LastError
    FROM dbo.Email_Comunicado ec
    WHERE ec.X_Id_Message = r.Codigo
    ORDER BY ec.Id DESC
) e
WHERE (@Q IS NULL
    OR r.Codigo LIKE @Q
    OR r.Email LIKE @Q
    OR r.NomeDestinatario LIKE @Q)
ORDER BY r.CreatedAt DESC
OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;",
            new { Q = like, Offset = offset, PageSize = pageSize },
            cancellationToken: ct));

        return (rows.ToList(), total);
    }

    public async Task<object> DashboardAsync(CancellationToken ct)
    {
        await using var cn = new SqlConnection(_connectionString);
        var totals = await cn.QueryFirstAsync(new CommandDefinition(@"
SELECT
    COUNT(1) AS Total,
    ISNULL(SUM(CASE WHEN r.Status IN ('Pending','Sent','delivered','open','click') THEN 1 ELSE 0 END), 0) AS Emails,
    ISNULL(SUM(CASE WHEN r.Status LIKE 'WhatsApp%' THEN 1 ELSE 0 END), 0) AS WhatsApp,
    COUNT(DISTINCT r.LoteId) AS Lotes
FROM dbo.Telegrama_Registro r;",
            cancellationToken: ct));

        var series = (await cn.QueryAsync(new CommandDefinition(@"
SELECT CONVERT(date, r.CreatedAt) AS Dia,
       COUNT(1) AS Total,
       ISNULL(SUM(CASE WHEN ISNULL(e.Status, r.Status) IN ('Sent','delivered','open','click') THEN 1 ELSE 0 END), 0) AS Enviados,
       ISNULL(SUM(CASE WHEN ISNULL(e.Status, r.Status) = 'Pending' THEN 1 ELSE 0 END), 0) AS Pendentes,
       ISNULL(SUM(CASE WHEN ISNULL(e.Status, r.Status) IN ('Error','Cancelled') THEN 1 ELSE 0 END), 0) AS Falhas
FROM dbo.Telegrama_Registro r
OUTER APPLY (
    SELECT TOP 1 Status
    FROM dbo.Email_Comunicado ec
    WHERE ec.X_Id_Message = r.Codigo
    ORDER BY ec.Id DESC
) e
WHERE r.CreatedAt >= DATEADD(day, -30, SYSUTCDATETIME())
GROUP BY CONVERT(date, r.CreatedAt)
ORDER BY Dia;",
            cancellationToken: ct))).ToList();

        var status = (await cn.QueryAsync(new CommandDefinition(@"
SELECT
    CASE
        WHEN r.Status IN ('processed','delivered','open','click','bounce','dropped','deferred','spam_report','unsubscribe') THEN r.Status
        ELSE ISNULL(e.Status, r.Status)
    END AS Status,
    COUNT(1) AS Cnt
FROM dbo.Telegrama_Registro r
OUTER APPLY (
    SELECT TOP 1 Status
    FROM dbo.Email_Comunicado ec
    WHERE ec.X_Id_Message = r.Codigo
    ORDER BY ec.Id DESC
) e
GROUP BY
    CASE
        WHEN r.Status IN ('processed','delivered','open','click','bounce','dropped','deferred','spam_report','unsubscribe') THEN r.Status
        ELSE ISNULL(e.Status, r.Status)
    END;",
            cancellationToken: ct))).ToList();

        return new
        {
            total = IntVal(totals.Total),
            emails = IntVal(totals.Emails),
            whatsApp = IntVal(totals.WhatsApp),
            lotes = IntVal(totals.Lotes),
            series = series.Select(r => new
            {
                dia = r.Dia,
                total = IntVal(r.Total),
                enviados = IntVal(r.Enviados),
                pendentes = IntVal(r.Pendentes),
                falhas = IntVal(r.Falhas)
            }),
            status = status.Select(r => new
            {
                status = (string?)r.Status ?? "",
                cnt = IntVal(r.Cnt)
            })
        };
    }

    private async Task<(long RegistroId, Guid CartaId, string Status)> PersistAndDispatchAsync(
        SqlConnection cn,
        SqlTransaction tx,
        long loteId,
        Guid? templateId,
        string origem,
        string codigo,
        string renderedHtml,
        string? subject,
        string? nome,
        string? email,
        string? email2,
        string? email3,
        string? whatsapp1,
        string? whatsapp2,
        byte firstStep,
        string user,
        CancellationToken ct)
    {
        var sendGridTemplateId = _configuration.GetSection("SendGrid:TemplateId").Value
            ?? throw new InvalidOperationException("Configure SendGrid:TemplateId para liberar envio.");

        var queueEmail = ComunicadoEspecialContactSequence.IsEmailStep(firstStep);
        var sendTo = queueEmail
            ? ComunicadoEspecialContactSequence.GetValueAtStep(firstStep, email, email2, email3, whatsapp1, whatsapp2)
            : ComunicadoEspecialContactSequence.ArchivePlaceholderEmail(codigo);

        var emailHtml = ComunicadosEspeciaisHtmlImageInliner.PrepareHtmlForEmail(renderedHtml, _templatePublicBaseUrl);
        var pdfHtml = await ComunicadosEspeciaisHtmlImageInliner.PrepareHtmlForPdfAsync(renderedHtml, _webRoot, ct);
        var notification = ComunicadosEspeciaisSendGridJsonBuilder.Create(
            sendGridTemplateId,
            codigo,
            codigo,
            sendTo ?? "",
            _fromName,
            _fromEmail,
            string.IsNullOrWhiteSpace(subject) ? "Telegrama" : subject.Trim(),
            emailHtml,
            pdfHtml);

        var stamped = await _stamper.StampAsync(notification.ToJsonString(), ct);
        var stampedBytes = ComunicadosEspeciaisSendGridJsonBuilder.ToUtf8Bytes(stamped.UpdatedJson);

        string? queueBlobPath = null;
        if (queueEmail)
            queueBlobPath = await _queuePublisher.PublishAsync(stampedBytes, codigo, ct);

        var joinJson = BuildJoinJson(codigo, stamped.UpdatedJson, stamped.StampJson);
        var joinPath = $"{_joinBlobPrefix}/{codigo}.json";
        await _blobService.UploadAsync(joinPath, Encoding.UTF8.GetBytes(joinJson), ct);

        var htmlHash = SHA256.HashData(Encoding.UTF8.GetBytes(renderedHtml));
        var cartaId = Guid.NewGuid();
        await cn.ExecuteAsync(new CommandDefinition(@"
INSERT INTO dbo.Telegrama_Carta
    (CartaId, TemplateId, LoteId, Codigo, Origem, Subject, HtmlSnapshot, ContentHash, Status, CreatedBy)
VALUES
    (@CartaId, @TemplateId, @LoteId, @Codigo, @Origem, @Subject, @HtmlSnapshot, @ContentHash, 'Released', @CreatedBy);",
            new
            {
                CartaId = cartaId,
                TemplateId = templateId,
                LoteId = loteId,
                Codigo = codigo,
                Origem = origem,
                Subject = Trunc(subject, 500),
                HtmlSnapshot = renderedHtml,
                ContentHash = htmlHash,
                CreatedBy = user
            },
            transaction: tx,
            cancellationToken: ct));

        var status = queueEmail ? "Pending" : ComunicadoEspecialContactSequence.StatusWhatsAppReady;
        var registroId = await cn.ExecuteScalarAsync<long>(new CommandDefinition(@"
INSERT INTO dbo.Telegrama_Registro
    (LoteId, CartaId, Codigo, NomeDestinatario, Email, Email2, Email3, Whatsapp1, Whatsapp2,
     Status, Attempts, CurrentContactStep, ContactSequenceStatus, JoinPath, QueueBlobPath)
OUTPUT INSERTED.RegistroId
VALUES
    (@LoteId, @CartaId, @Codigo, @Nome, @Email, @Email2, @Email3, @Whatsapp1, @Whatsapp2,
     @Status, @Attempts, @Step, @Seq, @JoinPath, @QueueBlobPath);",
            new
            {
                LoteId = loteId,
                CartaId = cartaId,
                Codigo = codigo,
                Nome = Trunc(nome, 250),
                Email = Trunc(email, 320),
                Email2 = Trunc(email2, 320),
                Email3 = Trunc(email3, 320),
                Whatsapp1 = Trunc(whatsapp1, 20),
                Whatsapp2 = Trunc(whatsapp2, 20),
                Status = status,
                Attempts = queueEmail ? 1 : 0,
                Step = firstStep,
                Seq = ComunicadoEspecialContactSequence.SequenceActive,
                JoinPath = joinPath,
                QueueBlobPath = queueBlobPath
            },
            transaction: tx,
            cancellationToken: ct));

        await cn.ExecuteAsync(new CommandDefinition(@"
INSERT INTO dbo.Telegrama_Evento (RegistroId, EventType, ProviderId, RawJson)
VALUES (@RegistroId, 'released', @Codigo, @Raw);",
            new
            {
                RegistroId = registroId,
                Codigo = codigo,
                Raw = JsonSerializer.Serialize(new { origem, joinPath, queueBlobPath, queueEmail })
            },
            transaction: tx,
            cancellationToken: ct));

        return (registroId, cartaId, status);
    }

    private void EnsureReady()
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
            throw new InvalidOperationException("ConnectionStrings:DefaultConnection nao configurada.");
        if (!_stamper.IsConfigured)
            throw new InvalidOperationException("Serpro nao configurado para carimbo de tempo.");
        if (!_queuePublisher.IsConfigured)
            throw new InvalidOperationException("AzureStorage nao configurado para fila de e-mail.");
        if (string.IsNullOrWhiteSpace(_configuration.GetSection("SendGrid:TemplateId").Value))
            throw new InvalidOperationException("Configure SendGrid:TemplateId para liberar envio.");
        if (string.IsNullOrWhiteSpace(_fromEmail))
            throw new InvalidOperationException("Configure Telegrama:FromEmail ou NdiSp:RemetenteComunicado com um remetente verificado no SendGrid.");
    }

    private string BuildJoinJson(string codigo, string stampedNotificationJson, string stampJson)
    {
        var final = new JsonObject
        {
            ["X_Id_Message"] = codigo,
            ["source_base"] = codigo,
            ["destino_azure"] = _joinBlobPrefix,
            ["tipo"] = "TELEGRAMA",
            ["notificacao"] = JsonNode.Parse(stampedNotificationJson)?.DeepClone(),
            ["timestamp"] = JsonNode.Parse(stampJson)?.DeepClone(),
            ["eventos"] = new JsonArray()
        };
        return final.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static string NewCodigo()
    {
        var stamp = DateTimeOffset.Now.ToOffset(TimeSpan.FromHours(-3)).ToString("yyMMddHHmmss");
        return ("TG" + stamp + Guid.NewGuid().ToString("N")[..6]).ToUpperInvariant();
    }

    private static string ResolveFromEmail(string? configured, string? fallback)
    {
        var v = (configured ?? "").Trim();
        if (string.IsNullOrWhiteSpace(v)
            || v.Equals("telegrama@globalprinter.com.br", StringComparison.OrdinalIgnoreCase))
            return (fallback ?? "").Trim();
        return v;
    }

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "";

    private static int IntVal(object? value) =>
        value is null or DBNull ? 0 : Convert.ToInt32(value);

    private static string? Trunc(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var t = value.Trim();
        return t.Length <= max ? t : t[..max];
    }

    private sealed class DraftRow
    {
        public Guid DraftId { get; set; }
        public Guid? TemplateId { get; set; }
        public string Tipo { get; set; } = "";
        public string FileName { get; set; } = "";
        public string BlobPath { get; set; } = "";
        public int TotalRows { get; set; }
        public byte[]? FileHash { get; set; }
    }
}
