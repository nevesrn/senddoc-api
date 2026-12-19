using System.Data;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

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
    options.ServiceName = "SendDoc Notificacao Resend Worker";
});

builder.Services.Configure<NotificacaoResendOptions>(
    builder.Configuration.GetSection("NotificacaoResend"));
builder.Services.AddSingleton(sp =>
{
    var client = new HttpClient
    {
        BaseAddress = new Uri("https://api.sendgrid.com/v3/"),
        Timeout = TimeSpan.FromSeconds(30)
    };

    var apiKey = builder.Configuration["SendGrid:ApiKey"];
    if (!string.IsNullOrWhiteSpace(apiKey))
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

    return client;
});
builder.Services.AddSingleton<SendGridSuppressionClient>();
builder.Services.AddHostedService<ResendWorker>();

await builder.Build().RunAsync();

sealed class ResendWorker(
    IConfiguration cfg,
    IOptions<NotificacaoResendOptions> options,
    SendGridSuppressionClient sendGrid,
    ILogger<ResendWorker> log) : BackgroundService
{
    private readonly NotificacaoResendOptions _opt = options.Value;

    // Status 0 + Email_Comunicado Sent: webhook nao gravou 11 (processed), mas o 1o envio ocorreu.
    // Nunca reenviar 12/13/14 (entregue/abriu/clicou).
    private const string ResendEligibleEmailFilter = @"
(
    e.StatusEnvio IN (11, 21, 22, 23, 27, 28)
    OR (e.StatusEnvio = 0 AND ec.Status = 'Sent')
)";

    private const string ResendUpdatableStatusFilter = "(0, 11, 21, 22, 23, 27, 28)";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        log.LogInformation("[OK] Worker iniciado. PollMinutes={PollMinutes}, DryRun={DryRun}", _opt.PollMinutes, _opt.DryRun);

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

        log.LogInformation("[OK] Worker encerrado.");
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
            log.LogError(ex, "[ERRO] Falha no ciclo do worker de reenvio.");
        }
    }

    private async Task<SqlConnection> OpenSqlWithRetryAsync(CancellationToken ct)
    {
        var connStr = cfg.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connStr))
            throw new InvalidOperationException("ConnectionStrings:DefaultConnection nao configurada.");

        Exception? lastError = null;
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                var conn = new SqlConnection(connStr);
                await conn.OpenAsync(ct);
                if (attempt > 1)
                    log.LogInformation("[OK] SQL reconectado na tentativa {Attempt}.", attempt);
                return conn;
            }
            catch (Exception ex) when (attempt < 5 && IsTransientSqlError(ex))
            {
                lastError = ex;
                log.LogWarning(ex, "[ERRO] SQL indisponivel tentativa {Attempt}/5.", attempt);
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct);
            }
        }

        throw new InvalidOperationException("Nao foi possivel abrir conexao SQL apos 5 tentativas.", lastError);
    }

    private static bool IsTransientSqlError(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is SqlException sql)
            {
                if (sql.Number is -2 or 53 or 4060 or 40197 or 40501 or 40613 or 49918 or 49919 or 49920)
                    return true;
            }

            if (current is TimeoutException or IOException)
                return true;
        }

        return false;
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        await using var conn = await OpenSqlWithRetryAsync(ct);

        var syncedSent = await SyncSentFilaToProcessedStatusAsync(conn, ct);
        if (syncedSent > 0)
            log.LogInformation("{Count} e-mail(s) notificacao: fila Sent -> StatusEnvio 11 (gap webhook).", syncedSent);

        var recovered = await RecoverLegacyBounceSkippedItemsAsync(conn, ct);
        if (recovered > 0)
            log.LogInformation("{Count} item(ns) BounceSuppressed reabertos para reclassificacao.", recovered);

        var closedDelivered = await CloseAlreadyDeliveredResendItemsAsync(conn, ct);
        if (closedDelivered > 0)
            log.LogInformation("{Count} item(ns) de reenvio encerrados por ja entregues (12/13/14).", closedDelivered);

        var created = await CreateEligibleBatchesAsync(conn);
        if (created > 0)
            log.LogInformation("{Count} lote(s) elegiveis criados.", created);

        var batches = (await conn.QueryAsync<ResendBatch>(new CommandDefinition(@"
SELECT TOP (@BatchSize)
    BatchId, Arquivo_Id, Arquivo_Nome, FirstSentAt, EligibleAt, In11EligibleAt, Status
FROM dbo.Notificacao_Resend_Batch WITH (READPAST)
WHERE Status IN ('Pending', 'Processing')
ORDER BY EligibleAt, BatchId;",
            new { _opt.BatchSize },
            commandTimeout: 60,
            cancellationToken: ct))).ToList();

        foreach (var batch in batches)
        {
            try
            {
                await ProcessBatchAsync(conn, batch, ct);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "[ERRO] Falha processando lote {BatchId}.", batch.BatchId);
            }
        }

        await RefreshIn11ReadinessAsync(conn, ct);
    }

    private async Task<int> CreateEligibleBatchesAsync(SqlConnection conn)
    {
        return await conn.ExecuteAsync(new CommandDefinition($@"
;WITH Eligible AS (
    SELECT
        e.Arquivo_id,
        ea.Arquivo_Nome,
        MIN(COALESCE(CAST(ec.SentAt AS datetime2(3)), CAST(e.dtEnvio AS datetime2(3)))) AS FirstSentAt
    FROM dbo.Emails e WITH (NOLOCK)
    JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = e.Arquivo_id
    LEFT JOIN dbo.Email_Comunicado ec WITH (NOLOCK) ON ec.X_Id_Message = e.X_Id_Message
    WHERE e.dtEnvio >= @StartDate
      AND e.X_Id_Message LIKE 'N%'
      AND e.Arquivo_id IS NOT NULL
      AND {ResendEligibleEmailFilter}
    GROUP BY e.Arquivo_id, ea.Arquivo_Nome
)
INSERT INTO dbo.Notificacao_Resend_Batch
    (Arquivo_Id, Arquivo_Nome, FirstSentAt, EligibleAt, In11EligibleAt, Status)
SELECT
    el.Arquivo_id,
    el.Arquivo_Nome,
    el.FirstSentAt,
    DATEADD(HOUR, @ResendAfterHours, el.FirstSentAt),
    DATEADD(HOUR, @In11AfterHours, el.FirstSentAt),
    'Pending'
FROM Eligible el
WHERE DATEADD(HOUR, @ResendAfterHours, el.FirstSentAt) <= SYSUTCDATETIME()
  AND NOT EXISTS (
      SELECT 1
      FROM dbo.Notificacao_Resend_Batch b WITH (NOLOCK)
      WHERE b.Arquivo_Id = el.Arquivo_id
  );",
            new
            {
                _opt.StartDate,
                _opt.ResendAfterHours,
                _opt.In11AfterHours
            },
            commandTimeout: 180));
    }

    private async Task<int> RecoverLegacyBounceSkippedItemsAsync(SqlConnection conn, CancellationToken ct)
    {
        if (!_opt.ReprocessLegacyBounceSuppressed)
            return 0;

        return await conn.ExecuteAsync(new CommandDefinition(@"
;WITH Recover AS (
    SELECT TOP (@BatchSize) i.ItemId, i.BatchId
    FROM dbo.Notificacao_Resend_Item i WITH (READPAST)
    JOIN dbo.Notificacao_Resend_Batch b WITH (READPAST) ON b.BatchId = i.BatchId
    WHERE i.Status = 'Skipped'
      AND i.SendGridAction = 'BounceSuppressed'
      AND (i.SendGridReason IS NULL OR i.SendGridReason = 'Email encontrado em bounces do SendGrid.')
      AND b.Status IN ('Processing', 'ResendCompleted')
    ORDER BY i.ItemId
)
UPDATE i
   SET Status = 'Pending',
       SendGridAction = NULL,
       SendGridReason = 'Reopened for bounce classification.',
       UpdatedAt = SYSUTCDATETIME()
FROM dbo.Notificacao_Resend_Item i
JOIN Recover r ON r.ItemId = i.ItemId;

UPDATE b
   SET Status = 'Processing',
       ResendCompletedAt = NULL,
       UpdatedAt = SYSUTCDATETIME()
FROM dbo.Notificacao_Resend_Batch b
WHERE EXISTS (
    SELECT 1
    FROM dbo.Notificacao_Resend_Item i WITH (NOLOCK)
    WHERE i.BatchId = b.BatchId
      AND i.Status = 'Pending'
);",
            new { _opt.BatchSize },
            commandTimeout: 120,
            cancellationToken: ct));
    }

    private async Task ProcessBatchAsync(SqlConnection conn, ResendBatch batch, CancellationToken ct)
    {
        log.LogInformation("Processando lote {BatchId} arquivo {ArquivoId} ({ArquivoNome}).", batch.BatchId, batch.Arquivo_Id, batch.Arquivo_Nome);

        await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Notificacao_Resend_Batch
   SET Status = 'Processing',
       UpdatedAt = SYSUTCDATETIME(),
       LastError = NULL
 WHERE BatchId = @BatchId;",
            new { batch.BatchId },
            cancellationToken: ct));

        await conn.ExecuteAsync(new CommandDefinition($@"
INSERT INTO dbo.Notificacao_Resend_Item
    (BatchId, X_Id_Message, dtVencimento, Email, StatusOriginal, StatusCurrent, Status)
SELECT
    @BatchId,
    e.X_Id_Message,
    e.dtVencimento,
    ecCliente.email,
    e.StatusEnvio,
    e.StatusEnvio,
    'Pending'
FROM dbo.Emails e WITH (NOLOCK)
JOIN dbo.Email_Cliente ecCliente WITH (NOLOCK) ON ecCliente.Id = e.Email_Cliente_Id
LEFT JOIN dbo.Email_Comunicado ec WITH (NOLOCK) ON ec.X_Id_Message = e.X_Id_Message
WHERE e.Arquivo_id = @ArquivoId
  AND e.X_Id_Message LIKE 'N%'
  AND {ResendEligibleEmailFilter}
  AND NOT EXISTS (
      SELECT 1
      FROM dbo.Notificacao_Resend_Item i WITH (NOLOCK)
      WHERE i.BatchId = @BatchId
        AND i.X_Id_Message = e.X_Id_Message
        AND i.dtVencimento = e.dtVencimento
  );",
            new { batch.BatchId, ArquivoId = batch.Arquivo_Id },
            commandTimeout: 120,
            cancellationToken: ct));

        var items = (await conn.QueryAsync<ResendItem>(new CommandDefinition(@"
SELECT TOP (@BatchSize)
    ItemId, BatchId, X_Id_Message, dtVencimento, Email, StatusOriginal, StatusCurrent
FROM dbo.Notificacao_Resend_Item WITH (READPAST)
WHERE BatchId = @BatchId
  AND Status = 'Pending'
ORDER BY ItemId;",
            new { batch.BatchId, _opt.BatchSize },
            commandTimeout: 60,
            cancellationToken: ct))).ToList();

        foreach (var item in items)
        {
            try
            {
                await ProcessItemAsync(conn, item, ct);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "[ERRO] Falha processando item {ItemId} ({XIdMessage}).", item.ItemId, item.X_Id_Message);
            }
        }

        var pending = await conn.ExecuteScalarAsync<int>(new CommandDefinition(@"
SELECT COUNT(1)
FROM dbo.Notificacao_Resend_Item WITH (NOLOCK)
WHERE BatchId = @BatchId
  AND Status = 'Pending';",
            new { batch.BatchId },
            cancellationToken: ct));

        var queued = await conn.ExecuteScalarAsync<int>(new CommandDefinition(@"
SELECT COUNT(1)
FROM dbo.Notificacao_Resend_Item WITH (NOLOCK)
WHERE BatchId = @BatchId
  AND Status = 'Queued';",
            new { batch.BatchId },
            cancellationToken: ct));

        if (pending == 0 && queued == 0)
        {
            await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Notificacao_Resend_Batch
   SET Status = 'ResendCompleted',
       ResendCompletedAt = COALESCE(ResendCompletedAt, SYSUTCDATETIME()),
       UpdatedAt = SYSUTCDATETIME()
 WHERE BatchId = @BatchId;",
                new { batch.BatchId },
                cancellationToken: ct));
        }
    }

    private async Task ProcessItemAsync(SqlConnection conn, ResendItem item, CancellationToken ct)
    {
        var normalizedEmail = (item.Email ?? "").Trim();
        if (string.IsNullOrWhiteSpace(normalizedEmail))
        {
            await MarkItemAsync(conn, item.ItemId, "Skipped", "NoEmail", "Email vazio.", null, null, ct);
            return;
        }

        var currentStatus = await conn.ExecuteScalarAsync<int?>(new CommandDefinition(@"
SELECT TOP 1 e.StatusEnvio
FROM dbo.Emails e WITH (NOLOCK)
WHERE e.X_Id_Message = @XIdMessage
  AND e.dtVencimento = @DtVencimento;",
            new { XIdMessage = item.X_Id_Message, item.DtVencimento },
            commandTimeout: 60,
            cancellationToken: ct));

        if (currentStatus is 12 or 13 or 14)
        {
            await MarkItemAsync(
                conn,
                item.ItemId,
                "Skipped",
                "AlreadyDelivered",
                $"StatusEnvio={currentStatus}; notificacao ja entregue.",
                null,
                null,
                ct);
            return;
        }

        var sg = await sendGrid.CheckAsync(
            normalizedEmail,
            _opt.RemoveSendGridBlocks,
            _opt.RemoveTemporaryBounces,
            _opt.RemoveSpamReports,
            _opt.RemoveHardBounces,
            ct);
        if (!sg.CanResend)
        {
            await MarkItemAsync(conn, item.ItemId, "Skipped", sg.Action, sg.Reason, null, null, ct);
            await ApplySuppressionStatusToEmailAsync(conn, item, sg.Action, ct);
            return;
        }

        var xId = item.X_Id_Message.Trim().ToUpperInvariant();

        if (_opt.DryRun)
        {
            await MarkItemAsync(conn, item.ItemId, "DryRun", sg.Action, sg.Reason, null, null, ct);
            return;
        }

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var queueRow = await conn.QueryFirstOrDefaultAsync<EmailComunicadoQueueRow>(new CommandDefinition(@"
SELECT TOP 1 Id, FilePath
FROM dbo.Email_Comunicado WITH (UPDLOCK, ROWLOCK)
WHERE X_Id_Message = @XIdMessage
  AND Tipo = @Tipo
ORDER BY CreatedAt DESC, Id DESC;",
                new
                {
                    XIdMessage = item.X_Id_Message,
                    Tipo = _opt.QueueTipo
                },
                transaction: tx,
                commandTimeout: 120,
                cancellationToken: ct));

            if (queueRow is null)
            {
                await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Notificacao_Resend_Item
   SET Status = 'Skipped',
       SendGridAction = 'EmailComunicadoNotFound',
       SendGridReason = 'Linha original nao encontrada em dbo.Email_Comunicado.',
       UpdatedAt = SYSUTCDATETIME()
 WHERE ItemId = @ItemId;",
                    new { item.ItemId },
                    transaction: tx,
                    commandTimeout: 120,
                    cancellationToken: ct));

                await tx.CommitAsync(ct);
                return;
            }

            var updated = await conn.ExecuteAsync(new CommandDefinition($@"
UPDATE dbo.Emails
   SET StatusEnvio = @StatusResend
 WHERE X_Id_Message = @XIdMessage
   AND dtVencimento = @DtVencimento
   AND StatusEnvio IN {ResendUpdatableStatusFilter};",
                new
                {
                    _opt.StatusResend,
                    XIdMessage = item.X_Id_Message,
                    item.DtVencimento
                },
                transaction: tx,
                commandTimeout: 120,
                cancellationToken: ct));

            if (updated == 0)
            {
                var liveStatus = await conn.ExecuteScalarAsync<int?>(new CommandDefinition(@"
SELECT TOP 1 StatusEnvio
FROM dbo.Emails WITH (NOLOCK)
WHERE X_Id_Message = @XIdMessage
  AND dtVencimento = @DtVencimento;",
                    new { XIdMessage = item.X_Id_Message, item.DtVencimento },
                    transaction: tx,
                    commandTimeout: 120,
                    cancellationToken: ct));

                var skipAction = liveStatus is 12 or 13 or 14 ? "AlreadyDelivered" : sg.Action;
                var skipReason = liveStatus is 12 or 13 or 14
                    ? $"StatusEnvio={liveStatus}; notificacao ja entregue."
                    : "Status changed before queue insert.";

                await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Notificacao_Resend_Item
   SET Status = 'Skipped',
       SendGridAction = @Action,
       SendGridReason = @Reason,
       FinalStatus = COALESCE(@FinalStatus, FinalStatus),
       StatusCurrent = COALESCE(@FinalStatus, StatusCurrent),
       UpdatedAt = SYSUTCDATETIME()
 WHERE ItemId = @ItemId;",
                    new
                    {
                        item.ItemId,
                        Action = skipAction,
                        Reason = skipReason,
                        FinalStatus = liveStatus
                    },
                    transaction: tx,
                    commandTimeout: 120,
                    cancellationToken: ct));

                await tx.CommitAsync(ct);
                return;
            }

            await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Email_Comunicado
   SET Status = @Status,
       LastError = NULL,
       UpdatedAt = SYSUTCDATETIME()
 WHERE Id = @Id;",
                new
                {
                    queueRow.Id,
                    Status = _opt.QueueStatus,
                },
                transaction: tx,
                commandTimeout: 120,
                cancellationToken: ct));

            await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Notificacao_Resend_Item
   SET Status = 'Queued',
       SendGridAction = @Action,
       SendGridReason = @Reason,
       FilePath = @FilePath,
       EmailComunicadoId = @EmailComunicadoId,
       StatusCurrent = @StatusResend,
       UpdatedAt = SYSUTCDATETIME()
 WHERE ItemId = @ItemId;",
                new
                {
                    item.ItemId,
                    sg.Action,
                    sg.Reason,
                    queueRow.FilePath,
                    emailComunicadoId = queueRow.Id,
                    _opt.StatusResend
                },
                transaction: tx,
                commandTimeout: 120,
                cancellationToken: ct));

            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    private static int? MapSkipActionToStatusEnvio(string? action) =>
        (action ?? "").Trim() switch
        {
            "HardBounceSuppressed" or "BounceSuppressed" => 21,
            "TemporaryBounceSuppressed" => 22,
            "SpamReportSuppressed" or "GlobalUnsubscribe" => 23,
            _ => null
        };

    private static Task<int> ApplySuppressionStatusToEmailAsync(
        SqlConnection conn,
        ResendItem item,
        string? sendGridAction,
        CancellationToken ct)
    {
        var status = MapSkipActionToStatusEnvio(sendGridAction);
        if (status is null)
            return Task.FromResult(0);

        return conn.ExecuteAsync(new CommandDefinition(@"
UPDATE e
   SET StatusEnvio = @StatusEnvio
FROM dbo.Emails e
WHERE e.X_Id_Message = @XIdMessage
  AND e.dtVencimento = @DtVencimento
  AND e.StatusEnvio IN (0, 11, 31);

UPDATE dbo.Notificacao_Resend_Item
   SET FinalStatus = @StatusEnvio,
       StatusCurrent = @StatusEnvio,
       UpdatedAt = SYSUTCDATETIME()
 WHERE ItemId = @ItemId
   AND Status = N'Skipped';",
            new
            {
                StatusEnvio = status.Value,
                XIdMessage = item.X_Id_Message,
                item.DtVencimento,
                item.ItemId
            },
            commandTimeout: 60,
            cancellationToken: ct));
    }

    private static Task<int> SyncSuppressedSkipsToEmailStatusAsync(SqlConnection conn, CancellationToken ct) =>
        conn.ExecuteAsync(new CommandDefinition(@"
UPDATE e
   SET StatusEnvio = mapped.NewStatus
FROM dbo.Emails e
INNER JOIN dbo.Notificacao_Resend_Item i
        ON i.X_Id_Message = e.X_Id_Message AND i.dtVencimento = e.dtVencimento
CROSS APPLY (
    SELECT CASE
        WHEN i.SendGridAction IN (N'HardBounceSuppressed', N'BounceSuppressed') THEN 21
        WHEN i.SendGridAction = N'TemporaryBounceSuppressed' THEN 22
        WHEN i.SendGridAction IN (N'SpamReportSuppressed', N'GlobalUnsubscribe') THEN 23
        ELSE NULL
    END AS NewStatus
) mapped
WHERE i.Status = N'Skipped'
  AND mapped.NewStatus IS NOT NULL
  AND e.StatusEnvio IN (0, 11, 31);

UPDATE i
   SET FinalStatus = e.StatusEnvio,
       StatusCurrent = e.StatusEnvio,
       UpdatedAt = SYSUTCDATETIME()
FROM dbo.Notificacao_Resend_Item i
INNER JOIN dbo.Emails e ON e.X_Id_Message = i.X_Id_Message AND e.dtVencimento = i.dtVencimento
WHERE i.Status = N'Skipped'
  AND i.SendGridAction IN (
        N'HardBounceSuppressed', N'BounceSuppressed', N'TemporaryBounceSuppressed',
        N'SpamReportSuppressed', N'GlobalUnsubscribe')
  AND (i.FinalStatus IS NULL OR i.FinalStatus IN (0, 11, 31))
  AND e.StatusEnvio NOT IN (0, 11, 31);",
            commandTimeout: 120,
            cancellationToken: ct));

    private static Task MarkItemAsync(
        SqlConnection conn,
        long itemId,
        string status,
        string? action,
        string? reason,
        string? filePath,
        long? emailComunicadoId,
        CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(reason) && reason.Length > 3800)
            reason = reason.Substring(0, 3800);
        if (!string.IsNullOrEmpty(action) && action.Length > 40)
            action = action.Substring(0, 40);

        return conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Notificacao_Resend_Item
   SET Status = @Status,
       SendGridAction = @Action,
       SendGridReason = @Reason,
       FilePath = COALESCE(@FilePath, FilePath),
       EmailComunicadoId = COALESCE(@EmailComunicadoId, EmailComunicadoId),
       UpdatedAt = SYSUTCDATETIME()
 WHERE ItemId = @ItemId;",
            new
            {
                ItemId = itemId,
                Status = status,
                Action = action,
                Reason = reason,
                FilePath = filePath,
                EmailComunicadoId = emailComunicadoId
            },
            cancellationToken: ct));
    }

    /// <summary>
    /// Primeiro envio: Email_Comunicado ja Sent mas webhook nao promoveu StatusEnvio (0).
    /// Mantem portal/snapshot alinhados ate o SendGridWebhookProcessor processar o evento.
    /// </summary>
    private Task<int> SyncSentFilaToProcessedStatusAsync(SqlConnection conn, CancellationToken ct)
    {
        return conn.ExecuteAsync(new CommandDefinition(@"
UPDATE e
   SET e.StatusEnvio = 11
FROM dbo.Emails e
JOIN dbo.Email_Comunicado ec ON ec.X_Id_Message = e.X_Id_Message
WHERE e.StatusEnvio = 0
  AND ec.Status = 'Sent'
  AND e.dtEnvio >= @StartDate
  AND (
        NULLIF(LTRIM(RTRIM(e.Produto)), N'') = N'Notificacao'
     OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = N'N'
  );",
            new { _opt.StartDate },
            commandTimeout: 120,
            cancellationToken: ct));
    }

    private static Task<int> CloseAlreadyDeliveredResendItemsAsync(SqlConnection conn, CancellationToken ct)
    {
        return conn.ExecuteAsync(new CommandDefinition(@"
UPDATE i
   SET Status = 'Skipped',
       SendGridAction = 'AlreadyDelivered',
       SendGridReason = 'StatusEnvio entregue/aberto/clicou; reenvio nao aplicavel.',
       FinalStatus = e.StatusEnvio,
       StatusCurrent = e.StatusEnvio,
       UpdatedAt = SYSUTCDATETIME()
FROM dbo.Notificacao_Resend_Item i
JOIN dbo.Emails e ON e.X_Id_Message = i.X_Id_Message AND e.dtVencimento = i.dtVencimento
WHERE i.Status IN ('Pending', 'Queued')
  AND e.StatusEnvio IN (12, 13, 14);",
            commandTimeout: 120,
            cancellationToken: ct));
    }

    private async Task RefreshIn11ReadinessAsync(SqlConnection conn, CancellationToken ct)
    {
        var synced = await SyncSuppressedSkipsToEmailStatusAsync(conn, ct);
        if (synced > 0)
            log.LogInformation("{Count} e-mail(s) atualizados apos Skipped por supressao SendGrid (portal/snapshot).", synced);

        await CloseAlreadyDeliveredResendItemsAsync(conn, ct);

        await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE i
   SET FinalStatus = e.StatusEnvio,
       StatusCurrent = e.StatusEnvio,
       UpdatedAt = SYSUTCDATETIME()
FROM dbo.Notificacao_Resend_Item i
JOIN dbo.Notificacao_Resend_Batch b ON b.BatchId = i.BatchId
JOIN dbo.Emails e ON e.X_Id_Message = i.X_Id_Message AND e.dtVencimento = i.dtVencimento
WHERE b.Status = 'ResendCompleted'
  AND i.Status = 'Queued'
  AND (i.FinalStatus IS NULL OR i.FinalStatus <> e.StatusEnvio);",
            commandTimeout: 120,
            cancellationToken: ct));

        await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE i
   SET Status = 'Skipped',
       SendGridAction = COALESCE(NULLIF(LTRIM(RTRIM(SendGridAction)), ''), 'ResendComplete'),
       SendGridReason = COALESCE(NULLIF(LTRIM(RTRIM(SendGridReason)), ''), 'Concluido: StatusEnvio final e fila Sent.'),
       FinalStatus = e.StatusEnvio,
       StatusCurrent = e.StatusEnvio,
       UpdatedAt = SYSUTCDATETIME()
FROM dbo.Notificacao_Resend_Item i
JOIN dbo.Notificacao_Resend_Batch b ON b.BatchId = i.BatchId
JOIN dbo.Emails e ON e.X_Id_Message = i.X_Id_Message AND e.dtVencimento = i.dtVencimento
WHERE b.Status IN ('ResendCompleted', 'Processing')
  AND i.Status = 'Queued'
  AND (i.FinalStatus IS NULL OR i.FinalStatus IN (11, 31))
  AND e.StatusEnvio NOT IN (0, 31)
  AND EXISTS (
      SELECT 1
      FROM dbo.Email_Comunicado ec WITH (NOLOCK)
      WHERE ec.X_Id_Message = e.X_Id_Message
        AND ec.Status = 'Sent'
  );",
            commandTimeout: 120,
            cancellationToken: ct));

        await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE b
   SET Status = 'ResendCompleted',
       ResendCompletedAt = COALESCE(ResendCompletedAt, SYSUTCDATETIME()),
       UpdatedAt = SYSUTCDATETIME()
FROM dbo.Notificacao_Resend_Batch b
WHERE b.Status = 'Processing'
  AND NOT EXISTS (
      SELECT 1
      FROM dbo.Notificacao_Resend_Item i
      WHERE i.BatchId = b.BatchId
        AND i.Status = 'Pending'
  );",
            commandTimeout: 120,
            cancellationToken: ct));

        var ready = await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE b
   SET Status = 'In11Ready',
       In11ReadyAt = SYSUTCDATETIME(),
       UpdatedAt = SYSUTCDATETIME()
FROM dbo.Notificacao_Resend_Batch b
WHERE b.Status = 'ResendCompleted'
  AND b.In11EligibleAt <= SYSUTCDATETIME()
  AND NOT EXISTS (
      SELECT 1
      FROM dbo.Notificacao_Resend_Item i WITH (NOLOCK)
      WHERE i.BatchId = b.BatchId
        AND i.Status = 'Queued'
        AND (i.FinalStatus IS NULL OR i.FinalStatus IN (11, 31))
  );",
            commandTimeout: 120,
            cancellationToken: ct));

        if (ready > 0)
            log.LogInformation("{Count} lote(s) liberados para IN11.", ready);
    }
}

sealed class SendGridSuppressionClient(HttpClient http, ILogger<SendGridSuppressionClient> log)
{
    public async Task<SendGridDecision> CheckAsync(
        string email,
        bool removeBlocks,
        bool removeTemporaryBounces,
        bool removeSpamReports,
        bool removeHardBounces,
        CancellationToken ct)
    {
        if (http.DefaultRequestHeaders.Authorization is null)
            return new SendGridDecision(false, "SendGridNotConfigured", "SendGrid:ApiKey nao configurado.");

        var bounce = await GetBounceAsync(email, ct);
        if (bounce is not null)
        {
            var reason = BuildBounceReason(bounce);
            if (IsTemporaryBounce(bounce))
            {
                if (!removeTemporaryBounces)
                    return new SendGridDecision(false, "TemporaryBounceSuppressed", reason);

                var removed = await DeleteAsync($"suppression/bounces/{Uri.EscapeDataString(email)}", ct);
                return removed
                    ? new SendGridDecision(true, "TemporaryBounceRemoved", reason)
                    : new SendGridDecision(false, "TemporaryBounceRemoveFailed", reason);
            }

            if (removeHardBounces)
            {
                var removedHard = await DeleteAsync($"suppression/bounces/{Uri.EscapeDataString(email)}", ct);
                return removedHard
                    ? new SendGridDecision(true, "HardBounceRemoved", reason)
                    : new SendGridDecision(false, "HardBounceRemoveFailed", reason);
            }

            return new SendGridDecision(false, "HardBounceSuppressed", reason);
        }

        if (await ExistsAsync($"suppression/spam_reports/{Uri.EscapeDataString(email)}", ct))
        {
            if (removeSpamReports)
            {
                var removedSpam = await DeleteAsync($"suppression/spam_reports/{Uri.EscapeDataString(email)}", ct);
                if (removedSpam)
                    return new SendGridDecision(true, "SpamReportRemoved", "Spam report removido no SendGrid antes do reenvio.");

                return new SendGridDecision(false, "SpamReportRemoveFailed", "Email encontrado em spam reports do SendGrid.");
            }

            return new SendGridDecision(false, "SpamReportSuppressed", "Email encontrado em spam reports do SendGrid.");
        }

        if (await ExistsAsync($"asm/suppressions/global/{Uri.EscapeDataString(email)}", ct))
            return new SendGridDecision(false, "GlobalUnsubscribe", "Email encontrado em global unsubscribe do SendGrid.");

        if (await ExistsAsync($"suppression/blocks/{Uri.EscapeDataString(email)}", ct))
        {
            if (!removeBlocks)
                return new SendGridDecision(false, "BlockSuppressed", "Email encontrado em blocks do SendGrid.");

            var removed = await DeleteAsync($"suppression/blocks/{Uri.EscapeDataString(email)}", ct);
            return removed
                ? new SendGridDecision(true, "BlockRemoved", "Block removido no SendGrid antes do reenvio.")
                : new SendGridDecision(false, "BlockRemoveFailed", "Nao foi possivel remover block no SendGrid.");
        }

        return new SendGridDecision(true, "Allowed", "Sem supressao impeditiva no SendGrid.");
    }

    private async Task<SendGridBounce?> GetBounceAsync(string email, CancellationToken ct)
    {
        var path = $"suppression/bounces/{Uri.EscapeDataString(email)}";
        using var response = await http.GetAsync(path, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            log.LogWarning("Falha consultando SendGrid {Path}: {StatusCode} {Body}", path, (int)response.StatusCode, body);
            return new SendGridBounce(email, null, "SendGrid bounce lookup failed: " + body, null);
        }

        try
        {
            var list = JsonSerializer.Deserialize<List<SendGridBounce>>(body, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            return list?.FirstOrDefault(x => string.Equals(x.Email, email, StringComparison.OrdinalIgnoreCase))
                   ?? list?.FirstOrDefault();
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Falha interpretando resposta de bounce do SendGrid para {Email}: {Body}", email, body);
            return new SendGridBounce(email, null, body, null);
        }
    }

    private static string BuildBounceReason(SendGridBounce bounce)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(bounce.Status))
            parts.Add("status=" + bounce.Status.Trim());
        if (!string.IsNullOrWhiteSpace(bounce.Reason))
            parts.Add("reason=" + bounce.Reason.Trim());
        if (bounce.Created.HasValue)
            parts.Add("created=" + DateTimeOffset.FromUnixTimeSeconds(bounce.Created.Value).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        return parts.Count == 0 ? "Email encontrado em bounces do SendGrid." : string.Join(" | ", parts);
    }

    private static bool IsTemporaryBounce(SendGridBounce bounce)
    {
        var status = (bounce.Status ?? "").Trim();
        var reason = (bounce.Reason ?? "").Trim().ToLowerInvariant();

        if (status.StartsWith("4", StringComparison.Ordinal))
            return true;

        string[] hardMarkers =
        [
            "5.1.1",
            "5.1.10",
            "user unknown",
            "unknown user",
            "no such user",
            "no such recipient",
            "does not exist",
            "recipient address rejected",
            "invalid address",
            "invalid recipient",
            "mailbox not found",
            "account disabled",
            "domain not found",
            "bad destination mailbox address"
        ];

        if (hardMarkers.Any(x => reason.Contains(x, StringComparison.OrdinalIgnoreCase)))
            return false;

        string[] temporaryMarkers =
        [
            "temporar",
            "try again",
            "try later",
            "mailbox full",
            "quota",
            "over quota",
            "rate limit",
            "throttl",
            "greylist",
            "defer",
            "timed out",
            "timeout",
            "resources unavailable",
            "too many",
            "connection",
            "server busy",
            "service unavailable",
            "policy",
            "blocked"
        ];

        return temporaryMarkers.Any(x => reason.Contains(x, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<bool> ExistsAsync(string path, CancellationToken ct)
    {
        using var response = await http.GetAsync(path, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;

        if (response.IsSuccessStatusCode)
            return true;

        var body = await response.Content.ReadAsStringAsync(ct);
        log.LogWarning("Falha consultando SendGrid {Path}: {StatusCode} {Body}", path, (int)response.StatusCode, body);
        return true;
    }

    private async Task<bool> DeleteAsync(string path, CancellationToken ct)
    {
        using var response = await http.DeleteAsync(path, ct);
        if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound)
            return true;

        var body = await response.Content.ReadAsStringAsync(ct);
        log.LogWarning("Falha removendo SendGrid {Path}: {StatusCode} {Body}", path, (int)response.StatusCode, body);
        return false;
    }
}

sealed record SendGridDecision(bool CanResend, string Action, string Reason);
sealed record SendGridBounce(string? Email, long? Created, string? Reason, string? Status);

sealed class NotificacaoResendOptions
{
    public int PollMinutes { get; set; } = 15;
    public DateTime StartDate { get; set; } = new(2026, 5, 1);
    public int ResendAfterHours { get; set; } = 24;
    public int In11AfterHours { get; set; } = 48;
    public int BatchSize { get; set; } = 500;
    public int StatusResend { get; set; } = 31;
    public string QueueStatus { get; set; } = "Pending";
    public string QueueTipo { get; set; } = "N";
    public string QueuePrefix { get; set; } = "FILA";
    public bool RemoveSendGridBlocks { get; set; } = true;
    public bool RemoveTemporaryBounces { get; set; } = true;
    /// <summary>Remove spam report no SendGrid antes do reenvio (uso operacional pontual; risco de compliance).</summary>
    public bool RemoveSpamReports { get; set; }
    /// <summary>Remove bounce permanente no SendGrid antes do reenvio (uso operacional pontual).</summary>
    public bool RemoveHardBounces { get; set; }
    public bool ReprocessLegacyBounceSuppressed { get; set; } = true;
    public bool DryRun { get; set; }
}

sealed class ResendBatch
{
    public long BatchId { get; set; }
    public int Arquivo_Id { get; set; }
    public string Arquivo_Nome { get; set; } = "";
    public DateTime FirstSentAt { get; set; }
    public DateTime EligibleAt { get; set; }
    public DateTime In11EligibleAt { get; set; }
    public string Status { get; set; } = "";
}

sealed class ResendItem
{
    public long ItemId { get; set; }
    public long BatchId { get; set; }
    public string X_Id_Message { get; set; } = "";
    public DateTime DtVencimento { get; set; }
    public string? Email { get; set; }
    public int StatusOriginal { get; set; }
    public int? StatusCurrent { get; set; }
}

sealed class EmailComunicadoQueueRow
{
    public long Id { get; set; }
    public string FilePath { get; set; } = "";
}
