using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using SendDoc.Api.Services.ComunicadosEspeciaisSequence;

var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddJsonFile("appsettings.local.json", optional: true, reloadOnChange: true);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options =>
{
    options.TimestampFormat = "yyyy-MM-dd HH:mm:ss ";
    options.SingleLine = true;
});
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "SendDoc Comunicado Especial Sequence Worker";
});
builder.Services.Configure<SequenceWorkerOptions>(builder.Configuration.GetSection("ComunicadosEspeciaisSequence"));
builder.Services.AddHostedService<SequenceWorker>();

await builder.Build().RunAsync();

sealed class SequenceWorker(
    IConfiguration cfg,
    IOptions<SequenceWorkerOptions> options,
    ILogger<SequenceWorker> log) : BackgroundService
{
    private readonly SequenceWorkerOptions _opt = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        log.LogInformation(
            "[OK] Sequence worker iniciado. PollMinutes={PollMinutes}, DeliveredWaitMinutes={DeliveredWaitMinutes}, DryRun={DryRun}",
            _opt.PollMinutes,
            _opt.DeliveredWaitMinutes,
            _opt.DryRun);

        while (!stoppingToken.IsCancellationRequested)
        {
            await RunOnceSafeAsync(stoppingToken);
            log.LogInformation("[OK] Ciclo concluido. Aguardando {PollMinutes} min.", _opt.PollMinutes);

            try
            {
                await Task.Delay(TimeSpan.FromMinutes(Math.Max(1, _opt.PollMinutes)), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        log.LogInformation("[OK] Sequence worker encerrado.");
    }

    private async Task RunOnceSafeAsync(CancellationToken ct)
    {
        try
        {
            await RunOnceAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log.LogError(ex, "[ERRO] Falha no ciclo do sequence worker.");
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        var connStr = cfg.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connStr))
            throw new InvalidOperationException("ConnectionStrings:DefaultConnection nao configurada.");

        await using var conn = new SqlConnection(connStr);
        await conn.OpenAsync(ct);

        var completedEmail = await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_Registro
   SET ContactSequenceStatus = 'Completed',
       UpdatedAt = SYSUTCDATETIME()
 WHERE ContactSequenceStatus = 'Active'
   AND LOWER(LTRIM(RTRIM(ISNULL(Status, '')))) IN ('open', 'click');",
            cancellationToken: ct));

        if (completedEmail > 0)
            log.LogInformation("{Count} registro(s) finalizados por open/click.", completedEmail);

        var completedWhatsApp = await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE r
   SET r.ContactSequenceStatus = 'Completed',
       r.UpdatedAt = SYSUTCDATETIME()
  FROM dbo.ComunicadoEspecial_Registro r
  JOIN dbo.ComunicadoEspecial_WhatsAppFluxo f ON f.RegistroId = r.RegistroId
 WHERE r.ContactSequenceStatus = 'Active'
   AND f.Step = 'details_sent';",
            cancellationToken: ct));

        if (completedWhatsApp > 0)
            log.LogInformation("{Count} registro(s) finalizados por WhatsApp (details_sent).", completedWhatsApp);

        var storageConn = ResolveStorageConnectionString(cfg);
        if (string.IsNullOrWhiteSpace(storageConn))
            throw new InvalidOperationException("AzureStorage:ConnectionString nao configurada.");

        var containerName = cfg["AzureStorage:Container"] ?? "repositorio";
        var container = new BlobContainerClient(storageConn, containerName);
        var joinPrefix = (_opt.JoinBlobPrefix ?? "COMUNICADOS").Trim().Trim('/');
        var queuePrefix = EnsureSlash(_opt.QueueDestPrefix ?? "FILA/");
        var sqlTable = _opt.QueueSqlTable ?? "Email_Comunicado";

        await ProcessEmailAdvanceAsync(conn, container, joinPrefix, queuePrefix, sqlTable, connStr, ct);
        await ProcessWhatsAppRejectedAsync(conn, ct);
        await ProcessWhatsAppReadyAsync(conn, ct);
        await ProcessWhatsAppAcceptedAsync(conn, container, joinPrefix, ct);
    }

    private async Task ProcessEmailAdvanceAsync(
        SqlConnection conn,
        BlobContainerClient container,
        string joinPrefix,
        string queuePrefix,
        string sqlTable,
        string connStr,
        CancellationToken ct)
    {
        var waitMinutes = Math.Max(5, _opt.DeliveredWaitMinutes);
        var candidates = (await conn.QueryAsync<SequenceCandidate>(new CommandDefinition(@"
SELECT
    r.RegistroId,
    r.Codigo,
    r.Email,
    r.Email2,
    r.Email3,
    r.Whatsapp1,
    r.Whatsapp2,
    r.CurrentContactStep,
    r.Status,
    r.LastEventAt
FROM dbo.ComunicadoEspecial_Registro r WITH (NOLOCK)
WHERE r.ContactSequenceStatus = 'Active'
  AND r.CurrentContactStep < 4
  AND LOWER(LTRIM(RTRIM(ISNULL(r.Status, '')))) = 'delivered'
  AND r.LastEventAt IS NOT NULL
  AND r.LastEventAt <= DATEADD(MINUTE, -@waitMinutes, SYSUTCDATETIME())
  AND NOT EXISTS (
      SELECT 1
      FROM dbo.ComunicadoEspecial_Evento e WITH (NOLOCK)
      WHERE e.RegistroId = r.RegistroId
        AND LOWER(e.EventType) IN ('open', 'click')
  )
  AND NOT EXISTS (
      SELECT 1
      FROM dbo.Email_Comunicado ec WITH (NOLOCK)
      WHERE ec.X_Id_Message = r.Codigo
        AND ec.Status IN ('Pending', 'Processing')
  );",
            new { waitMinutes },
            cancellationToken: ct))).ToList();

        if (candidates.Count == 0)
        {
            log.LogInformation("[OK] Nenhum registro elegivel para proximo e-mail.");
            return;
        }

        log.LogInformation("{Count} registro(s) elegiveis para proximo contato apos e-mail.", candidates.Count);

        foreach (var item in candidates)
        {
            ct.ThrowIfCancellationRequested();

            var nextStep = ComunicadoEspecialContactSequence.GetNextStep(
                item.CurrentContactStep,
                item.Email,
                item.Email2,
                item.Email3,
                item.Whatsapp1,
                item.Whatsapp2);

            if (nextStep is null)
            {
                await MarkExhaustedAsync(conn, item.RegistroId, ct);
                log.LogInformation("RegistroId={RegistroId} esgotou contatos.", item.RegistroId);
                continue;
            }

            if (_opt.DryRun)
            {
                log.LogInformation("[DryRun] RegistroId={RegistroId} avancaria para step {Step}.", item.RegistroId, nextStep);
                continue;
            }

            try
            {
                if (ComunicadoEspecialContactSequence.IsEmailStep(nextStep.Value))
                {
                    var nextEmail = ComunicadoEspecialContactSequence.GetValueAtStep(
                        nextStep.Value,
                        item.Email,
                        item.Email2,
                        item.Email3,
                        item.Whatsapp1,
                        item.Whatsapp2);

                    if (string.IsNullOrWhiteSpace(nextEmail))
                    {
                        await MarkExhaustedAsync(conn, item.RegistroId, ct);
                        continue;
                    }

                    var joinPath = $"{joinPrefix}/{item.Codigo}.json";
                    var joinJson = await DownloadTextAsync(container, joinPath, ct);
                    if (string.IsNullOrWhiteSpace(joinJson))
                    {
                        log.LogWarning("Join JSON ausente para Codigo={Codigo}.", item.Codigo);
                        continue;
                    }

                    var updatedNotification = BuildNotificationForEmail(joinJson, nextEmail);
                    if (updatedNotification is null)
                    {
                        log.LogWarning("Nao foi possivel montar notificacao para Codigo={Codigo}.", item.Codigo);
                        continue;
                    }

                    var stampedBytes = Encoding.UTF8.GetBytes(updatedNotification);
                    var queueBlobPath = await PublishQueueAsync(
                        container,
                        queuePrefix,
                        sqlTable,
                        connStr,
                        stampedBytes,
                        item.Codigo,
                        ct);

                    await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_Registro
   SET Email = @Email,
       CurrentContactStep = @NextStep,
       Status = 'Pending',
       Attempts = ISNULL(Attempts, 0) + 1,
       UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;",
                        new
                        {
                            item.RegistroId,
                            Email = Trunc(nextEmail, 320),
                            NextStep = nextStep.Value
                        },
                        cancellationToken: ct));

                    await InsertSequenceEventAsync(conn, item.RegistroId, item.CurrentContactStep, nextStep.Value, nextEmail, queueBlobPath, ct);
                    log.LogInformation("[OK] RegistroId={RegistroId} avancou para e-mail step {Step} ({Email}).", item.RegistroId, nextStep, nextEmail);
                }
                else
                {
                    await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_Registro
   SET CurrentContactStep = @NextStep,
       Status = @WhatsAppReady,
       UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;",
                        new
                        {
                            item.RegistroId,
                            NextStep = nextStep.Value,
                            WhatsAppReady = ComunicadoEspecialContactSequence.StatusWhatsAppReady
                        },
                        cancellationToken: ct));

                    await InsertSequenceEventAsync(conn, item.RegistroId, item.CurrentContactStep, nextStep.Value, null, null, ct);
                    log.LogInformation("[OK] RegistroId={RegistroId} esgotou e-mails; WhatsApp step {Step} pronto.", item.RegistroId, nextStep);
                }
            }
            catch (Exception ex)
            {
                log.LogError(ex, "[ERRO] Falha ao avancar RegistroId={RegistroId}.", item.RegistroId);
            }
        }
    }

    private async Task ProcessWhatsAppRejectedAsync(SqlConnection conn, CancellationToken ct)
    {
        var rejected = (await conn.QueryAsync<WhatsAppRejectedCandidate>(new CommandDefinition(@"
SELECT
    r.RegistroId,
    r.Codigo,
    r.Email,
    r.Email2,
    r.Email3,
    r.Whatsapp1,
    r.Whatsapp2,
    r.CurrentContactStep,
    r.NomeOperadora,
    r.XIdMessage
FROM dbo.ComunicadoEspecial_Registro r WITH (NOLOCK)
JOIN dbo.ComunicadoEspecial_WhatsAppFluxo f WITH (NOLOCK) ON f.RegistroId = r.RegistroId
WHERE r.ContactSequenceStatus = 'Active'
  AND r.Status = 'WhatsAppPending'
  AND f.ConsentStatus = 'Rejected';",
            cancellationToken: ct))).ToList();

        foreach (var item in rejected)
        {
            ct.ThrowIfCancellationRequested();

            var nextStep = ComunicadoEspecialContactSequence.GetNextStep(
                item.CurrentContactStep,
                item.Email,
                item.Email2,
                item.Email3,
                item.Whatsapp1,
                item.Whatsapp2);

            if (nextStep is null || !ComunicadoEspecialContactSequence.IsWhatsAppStep(nextStep.Value))
            {
                await MarkExhaustedAsync(conn, item.RegistroId, ct);
                log.LogInformation("RegistroId={RegistroId} rejeitou WhatsApp e esgotou contatos.", item.RegistroId);
                continue;
            }

            if (_opt.DryRun)
            {
                log.LogInformation("[DryRun] RegistroId={RegistroId} tentaria WhatsApp step {Step} apos rejeicao.", item.RegistroId, nextStep);
                continue;
            }

            await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_Registro
   SET CurrentContactStep = @NextStep,
       Status = @WhatsAppReady,
       UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;",
                new
                {
                    item.RegistroId,
                    NextStep = nextStep.Value,
                    WhatsAppReady = ComunicadoEspecialContactSequence.StatusWhatsAppReady
                },
                cancellationToken: ct));

            log.LogInformation("[OK] RegistroId={RegistroId} rejeitou WhatsApp; proximo step {Step}.", item.RegistroId, nextStep);
        }
    }

    private async Task ProcessWhatsAppReadyAsync(SqlConnection conn, CancellationToken ct)
    {
        var ready = (await conn.QueryAsync<WhatsAppReadyCandidate>(new CommandDefinition(@"
SELECT
    r.RegistroId,
    r.Codigo,
    r.Email,
    r.Email2,
    r.Email3,
    r.Whatsapp1,
    r.Whatsapp2,
    r.CurrentContactStep,
    r.NomeOperadora,
    r.XIdMessage
FROM dbo.ComunicadoEspecial_Registro r WITH (NOLOCK)
WHERE r.ContactSequenceStatus = 'Active'
  AND r.Status = @WhatsAppReady
  AND r.CurrentContactStep >= 4;",
            new { WhatsAppReady = ComunicadoEspecialContactSequence.StatusWhatsAppReady },
            cancellationToken: ct))).ToList();

        if (ready.Count == 0)
        {
            log.LogInformation("[OK] Nenhum registro WhatsAppReady.");
            return;
        }

        var health = await ComunicadoEspecialWhatsAppHealthCheck.CheckAsync(cfg, ct);
        if (!health.IsHealthy)
        {
            log.LogWarning("[WARN] WhatsApp indisponivel: {Message}. Envio adiado.", health.Message);
            return;
        }

        foreach (var item in ready)
        {
            ct.ThrowIfCancellationRequested();

            var telefone = ComunicadoEspecialContactSequence.GetValueAtStep(
                item.CurrentContactStep,
                item.Email,
                item.Email2,
                item.Email3,
                item.Whatsapp1,
                item.Whatsapp2);

            if (string.IsNullOrWhiteSpace(telefone))
            {
                await MarkExhaustedAsync(conn, item.RegistroId, ct);
                continue;
            }

            if (_opt.DryRun)
            {
                log.LogInformation("[DryRun] RegistroId={RegistroId} enviaria consentimento para {Telefone}.", item.RegistroId, telefone);
                continue;
            }

            try
            {
                await ComunicadoEspecialWhatsAppConsentSender.SendConsentAsync(
                    conn,
                    cfg,
                    item.RegistroId,
                    item.Codigo,
                    telefone,
                    item.NomeOperadora,
                    item.XIdMessage,
                    ct);

                log.LogInformation("[OK] RegistroId={RegistroId} consentimento WhatsApp enviado ({Telefone}).", item.RegistroId, telefone);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "[ERRO] Falha ao enviar consentimento RegistroId={RegistroId}.", item.RegistroId);
            }
        }
    }

    private async Task ProcessWhatsAppAcceptedAsync(
        SqlConnection conn,
        BlobContainerClient container,
        string joinPrefix,
        CancellationToken ct)
    {
        if (!cfg.GetValue("ComunicadosEspeciaisSequence:PostConsentEnabled", true))
            return;

        var accepted = (await conn.QueryAsync<WhatsAppAcceptedCandidate>(new CommandDefinition(@"
SELECT
    r.RegistroId,
    r.Codigo,
    r.NomeOperadora,
    r.XIdMessage,
    f.TelefoneWhatsapp
FROM dbo.ComunicadoEspecial_Registro r WITH (NOLOCK)
JOIN dbo.ComunicadoEspecial_WhatsAppFluxo f WITH (NOLOCK) ON f.RegistroId = r.RegistroId
WHERE r.ContactSequenceStatus = 'Active'
  AND f.ConsentStatus = 'Accepted'
  AND f.Step = 'accepted';",
            cancellationToken: ct))).ToList();

        if (accepted.Count == 0)
        {
            log.LogInformation("[OK] Nenhum registro WhatsApp Accepted aguardando pos-consentimento.");
            return;
        }

        var health = await ComunicadoEspecialWhatsAppHealthCheck.CheckAsync(cfg, ct);
        if (!health.IsHealthy)
        {
            log.LogWarning("[WARN] WhatsApp indisponivel para pos-consentimento: {Message}.", health.Message);
            return;
        }

        foreach (var item in accepted)
        {
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(item.TelefoneWhatsapp))
            {
                log.LogWarning("[WARN] RegistroId={RegistroId} Accepted sem telefone.", item.RegistroId);
                continue;
            }

            if (_opt.DryRun)
            {
                log.LogInformation("[DryRun] RegistroId={RegistroId} enviaria pos-consentimento (PDF).", item.RegistroId);
                continue;
            }

            try
            {
                await ComunicadoEspecialWhatsAppPostConsentSender.SendPostConsentAsync(
                    conn,
                    cfg,
                    container,
                    joinPrefix,
                    item.RegistroId,
                    item.Codigo,
                    item.TelefoneWhatsapp,
                    item.NomeOperadora,
                    item.XIdMessage,
                    ct);

                log.LogInformation("[OK] RegistroId={RegistroId} pos-consentimento WhatsApp concluido.", item.RegistroId);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "[ERRO] Falha pos-consentimento RegistroId={RegistroId}.", item.RegistroId);
            }
        }
    }

    private static async Task MarkExhaustedAsync(SqlConnection conn, long registroId, CancellationToken ct)
    {
        await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_Registro
   SET ContactSequenceStatus = 'Exhausted',
       UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;",
            new { RegistroId = registroId },
            cancellationToken: ct));
    }

    private static async Task InsertSequenceEventAsync(
        SqlConnection conn,
        long registroId,
        byte fromStep,
        byte toStep,
        string? email,
        string? queueBlobPath,
        CancellationToken ct)
    {
        await conn.ExecuteAsync(new CommandDefinition(@"
INSERT INTO dbo.ComunicadoEspecial_Evento (RegistroId, EventType, EventAt, RawJson)
VALUES (@RegistroId, 'sequence_advance', SYSUTCDATETIME(), @RawJson);",
            new
            {
                RegistroId = registroId,
                RawJson = JsonSerializer.Serialize(new
                {
                    fromStep,
                    toStep,
                    email,
                    queueBlobPath
                })
            },
            cancellationToken: ct));
    }

    private static string? BuildNotificationForEmail(string joinJson, string nextEmail)
    {
        var root = JsonNode.Parse(joinJson)?.AsObject();
        var notification = root?["notificacao"]?.DeepClone()?.AsObject();
        if (notification is null)
            return null;

        var personalization = notification["personalizations"]?[0]?.AsObject();
        if (personalization is null)
            return null;

        var nomeRemetente = personalization["to"]?[0]?["name"]?.GetValue<string>() ?? "";
        personalization["to"] = new JsonArray
        {
            new JsonObject
            {
                ["email"] = nextEmail,
                ["name"] = nomeRemetente
            }
        };

        var dynamicData = personalization["dynamic_template_data"]?.AsObject();
        if (dynamicData is not null)
            dynamicData["email"] = nextEmail;

        return notification.ToJsonString();
    }

    private static async Task<string?> DownloadTextAsync(BlobContainerClient container, string blobPath, CancellationToken ct)
    {
        var blob = container.GetBlobClient(blobPath);
        if (!await blob.ExistsAsync(ct))
            return null;

        var response = await blob.DownloadContentAsync(ct);
        return response.Value.Content.ToString();
    }

    private static async Task<string> PublishQueueAsync(
        BlobContainerClient container,
        string destPrefix,
        string sqlTable,
        string sqlConnectionString,
        byte[] sendGridJsonBytes,
        string codigo,
        CancellationToken ct)
    {
        var dateKey = DateTimeOffset.Now.ToOffset(TimeSpan.FromHours(-3)).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var fileName = codigo + ".JSON";
        var blobName = $"{destPrefix}C/{dateKey}/{fileName}";

        await container.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: ct);
        var blob = container.GetBlobClient(blobName);

        await using var stream = new MemoryStream(sendGridJsonBytes, writable: false);
        await blob.UploadAsync(stream, overwrite: true, cancellationToken: ct);

        await using var conn = new SqlConnection(sqlConnectionString);
        await conn.OpenAsync(ct);

        var hash = SHA256.HashData(sendGridJsonBytes);
        var insertSql = $"""
INSERT INTO dbo.{sqlTable} (DateKey, FilePath, Tipo, Status, X_Id_Message, ContentHash)
VALUES (@dateKey, @filePath, @tipo, 'Pending', @xId, @hash);
""";

        try
        {
            await conn.ExecuteAsync(new CommandDefinition(insertSql, new
            {
                dateKey,
                filePath = blobName,
                tipo = 'C',
                xId = codigo,
                hash
            }, cancellationToken: ct));
        }
        catch (SqlException ex) when (ex.Number is 2627 or 2601)
        {
            var updateSql = $"""
UPDATE dbo.{sqlTable} WITH (ROWLOCK)
   SET Tipo = @tipo,
       X_Id_Message = COALESCE(@xId, X_Id_Message),
       ContentHash = COALESCE(@hash, ContentHash),
       Status = 'Pending'
 WHERE FilePath = @filePath;
""";
            await conn.ExecuteAsync(new CommandDefinition(updateSql, new
            {
                filePath = blobName,
                tipo = 'C',
                xId = codigo,
                hash
            }, cancellationToken: ct));
        }

        return blobName;
    }

    private static string ResolveStorageConnectionString(IConfiguration configuration)
    {
        var configured = configuration["AzureStorage:ConnectionString"] ?? "";
        if (!string.IsNullOrWhiteSpace(configured) && !configured.Contains("UseDevelopmentStorage", StringComparison.OrdinalIgnoreCase))
            return configured;

        var filesConn = configuration["AzureFiles:ConnectionString"];
        if (!string.IsNullOrWhiteSpace(filesConn) && !filesConn.Contains("UseDevelopmentStorage", StringComparison.OrdinalIgnoreCase))
            return filesConn;

        return configured;
    }

    private static string EnsureSlash(string value) =>
        string.IsNullOrWhiteSpace(value) ? "" : value.EndsWith('/') ? value : value + "/";

    private static string Trunc(string? value, int length) =>
        string.IsNullOrEmpty(value) ? "" : value.Length <= length ? value : value[..length];
}

sealed class SequenceWorkerOptions
{
    public int PollMinutes { get; set; } = 15;
    public int DeliveredWaitMinutes { get; set; } = 120;
    public string? JoinBlobPrefix { get; set; }
    public string? QueueDestPrefix { get; set; }
    public string? QueueSqlTable { get; set; }
    public bool DryRun { get; set; }
}

sealed class SequenceCandidate
{
    public long RegistroId { get; init; }
    public string Codigo { get; init; } = "";
    public string? Email { get; init; }
    public string? Email2 { get; init; }
    public string? Email3 { get; init; }
    public string? Whatsapp1 { get; init; }
    public string? Whatsapp2 { get; init; }
    public byte CurrentContactStep { get; init; }
    public string? Status { get; init; }
    public DateTime? LastEventAt { get; init; }
}

class WhatsAppReadyCandidate
{
    public long RegistroId { get; init; }
    public string Codigo { get; init; } = "";
    public string? Email { get; init; }
    public string? Email2 { get; init; }
    public string? Email3 { get; init; }
    public string? Whatsapp1 { get; init; }
    public string? Whatsapp2 { get; init; }
    public byte CurrentContactStep { get; init; }
    public string? NomeOperadora { get; init; }
    public string? XIdMessage { get; init; }
}

sealed class WhatsAppRejectedCandidate : WhatsAppReadyCandidate;

sealed class WhatsAppAcceptedCandidate
{
    public long RegistroId { get; init; }
    public string Codigo { get; init; } = "";
    public string? NomeOperadora { get; init; }
    public string? XIdMessage { get; init; }
    public string? TelefoneWhatsapp { get; init; }
}

