using System.Collections.Concurrent;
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
    options.ServiceName = "SendDoc Boleto Resend Worker";
});

builder.Services.Configure<BoletoResendOptions>(
    builder.Configuration.GetSection("BoletoResend"));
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
builder.Services.AddHostedService<BoletoResendWorker>();

await builder.Build().RunAsync();

sealed class BoletoResendWorker(
    IConfiguration cfg,
    IOptions<BoletoResendOptions> options,
    SendGridSuppressionClient sendGrid,
    ILogger<BoletoResendWorker> log) : BackgroundService
{
    private readonly BoletoResendOptions _opt = options.Value;
    private readonly ConcurrentDictionary<string, SendGridDecision> _emailCache = new(StringComparer.OrdinalIgnoreCase);

    private const string BoletoFilter = @"
(
    e.XId_Prefix IS NULL OR LTRIM(RTRIM(e.XId_Prefix)) = ''
)";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        log.LogInformation(
            "[OK] Worker iniciado. PollMinutes={PollMinutes} StartDate={StartDate:yyyy-MM-dd} MinVencimento={MinVenc:yyyy-MM-dd} Wave={Wave} DryRun={DryRun} BatchSize={BatchSize} MaxConcurrency={MaxConcurrency}",
            _opt.PollMinutes, _opt.StartDate, GetMinVencDate(), _opt.Wave, _opt.DryRun, _opt.BatchSize, _opt.MaxConcurrency);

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
            log.LogError(ex, "[ERRO] Falha no ciclo do worker de reenvio de boletos.");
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
            if (current is SqlException sql && sql.Number is -2 or 53 or 4060 or 40197 or 40501 or 40613 or 49918 or 49919 or 49920)
                return true;

            if (current is TimeoutException or IOException)
                return true;
        }

        return false;
    }

    private DateTime GetMinVencDate() => DateTime.Today.AddDays(1);

    private async Task RunOnceAsync(CancellationToken ct)
    {
        _emailCache.Clear();
        await using var conn = await OpenSqlWithRetryAsync(ct);
        await EnsureSchemaAsync(conn, ct);

        var minDate = GetMinVencDate();
        var minDateKey = minDate.ToString("yyyyMMdd");

        var parked = await ParkPastDueBatchesAsync(conn, minDate, minDateKey, ct);
        if (parked > 0)
            log.LogInformation("{Count} lote(s) com vencimento anterior a {MinVenc:yyyy-MM-dd} estacionados.", parked, minDate);

        if (!_opt.DryRun)
        {
            var reopened = await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE i
   SET Status = 'Pending',
       SendGridAction = NULL,
       SendGridReason = 'Reopened after DryRun.',
       UpdatedAt = SYSUTCDATETIME()
FROM dbo.Boleto_Resend_Item i
JOIN dbo.Boleto_Resend_Batch b ON b.BatchId = i.BatchId
WHERE i.Status = 'DryRun'
  AND b.Wave = @Wave
  AND b.VencTo >= @MinDate
  AND (b.DateKey IS NULL OR b.DateKey >= @MinDateKey);

UPDATE dbo.Boleto_Resend_Batch
   SET Status = 'Processing',
       ResendCompletedAt = NULL,
       UpdatedAt = SYSUTCDATETIME()
WHERE Wave = @Wave
  AND Status = 'ResendCompleted'
  AND VencTo >= @MinDate
  AND (DateKey IS NULL OR DateKey >= @MinDateKey)
  AND EXISTS (
      SELECT 1 FROM dbo.Boleto_Resend_Item i
      WHERE i.BatchId = Boleto_Resend_Batch.BatchId
        AND i.Status = 'Pending'
  );",
                new { _opt.Wave, MinDate = minDate, MinDateKey = minDateKey },
                commandTimeout: 120,
                cancellationToken: ct));
            if (reopened > 0)
                log.LogInformation("{Count} item(ns) DryRun reabertos para fila real.", reopened);
        }

        var closedDelivered = await CloseAlreadyDeliveredItemsAsync(conn, minDateKey, ct);
        if (closedDelivered > 0)
            log.LogInformation("{Count} item(ns) encerrados por ja entregues (12/13/14).", closedDelivered);

        var created = await CreateEligibleBatchesAsync(conn, minDate, ct);
        if (created > 0)
            log.LogInformation("{Count} lote(s) por vencimento criados.", created);

        while (!ct.IsCancellationRequested)
        {
            var batch = await conn.QueryFirstOrDefaultAsync<ResendBatch>(new CommandDefinition(@"
SELECT TOP 1
    BatchId, Wave, DateKey, VencFrom, VencTo, Status
FROM dbo.Boleto_Resend_Batch WITH (READPAST)
WHERE Status IN ('Pending', 'Processing')
  AND Wave = @Wave
  AND VencTo >= @MinDate
  AND (DateKey IS NULL OR DateKey >= @MinDateKey)
ORDER BY DateKey, VencFrom, BatchId;",
                new { _opt.Wave, MinDate = minDate, MinDateKey = minDateKey },
                commandTimeout: 60,
                cancellationToken: ct));

            if (batch == null)
                break;

            if (batch.VencTo.Date < minDate ||
                (!string.IsNullOrWhiteSpace(batch.DateKey) &&
                 string.CompareOrdinal(batch.DateKey, minDateKey) < 0))
            {
                break;
            }

            log.LogInformation(
                "Prioridade vencimento {DateKey} (mais proximo). Lote {BatchId}.",
                batch.DateKey ?? "(range)", batch.BatchId);

            try
            {
                var lastPending = int.MaxValue;
                var stalled = false;
                while (!ct.IsCancellationRequested)
                {
                    var slice = await ProcessBatchAsync(conn, batch, ct);
                    if (slice.Pending == 0)
                    {
                        log.LogInformation(
                            "Vencimento {DateKey} concluido neste worker.",
                            batch.DateKey ?? "(range)");
                        break;
                    }

                    if (slice.Taken == 0 || slice.Pending >= lastPending)
                    {
                        log.LogInformation(
                            "Vencimento {DateKey} pending={Pending} sem progresso nesta fatia; espera o proximo ciclo (nao pula para a frente).",
                            batch.DateKey ?? "(range)", slice.Pending);
                        stalled = true;
                        break;
                    }

                    lastPending = slice.Pending;
                    log.LogInformation(
                        "Vencimento {DateKey} fatia={Taken} pending={Pending}; permanece neste vencimento (nao avanca para a frente).",
                        batch.DateKey ?? "(range)", slice.Taken, slice.Pending);
                }

                if (stalled)
                    break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "[ERRO] Falha processando lote {BatchId} DateKey={DateKey}.", batch.BatchId, batch.DateKey);
                await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Boleto_Resend_Batch
   SET LastError = LEFT(@Err, 4000),
       UpdatedAt = SYSUTCDATETIME()
 WHERE BatchId = @BatchId;",
                    new { batch.BatchId, Err = ex.Message },
                    commandTimeout: 30,
                    cancellationToken: ct));
                break;
            }
        }
    }

    private async Task EnsureSchemaAsync(SqlConnection conn, CancellationToken ct)
    {
        await conn.ExecuteAsync(new CommandDefinition(@"
IF OBJECT_ID('dbo.Boleto_Resend_Batch', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.Boleto_Resend_Batch (
        BatchId           bigint IDENTITY(1,1) NOT NULL,
        Wave              varchar(20)  NOT NULL,
        DateKey           char(8)      NULL,
        VencFrom          date         NOT NULL,
        VencTo            date         NOT NULL,
        Status            varchar(30)  NOT NULL,
        CreatedAt         datetime2(3) NOT NULL CONSTRAINT DF_Boleto_Resend_Batch_CreatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedAt         datetime2(3) NOT NULL CONSTRAINT DF_Boleto_Resend_Batch_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        ResendCompletedAt datetime2(3) NULL,
        LastError         nvarchar(4000) NULL,
        CONSTRAINT PK_Boleto_Resend_Batch PRIMARY KEY CLUSTERED (BatchId)
    );
END;

IF OBJECT_ID('dbo.Boleto_Resend_Item', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.Boleto_Resend_Item (
        ItemId          bigint IDENTITY(1,1) NOT NULL,
        BatchId         bigint         NOT NULL,
        X_Id_Message    varchar(50)    NOT NULL,
        XId_Num         bigint         NULL,
        dtVencimento    datetime       NOT NULL,
        DateKey         char(8)        NOT NULL,
        Email           nvarchar(320)  NULL,
        StatusOriginal  int            NOT NULL,
        StatusCurrent   int            NULL,
        SendGridAction  varchar(40)    NULL,
        SendGridReason  nvarchar(4000) NULL,
        FilePath        nvarchar(512)  NULL,
        EmailReenvioId  bigint         NULL,
        Status          varchar(30)    NOT NULL,
        CreatedAt       datetime2(3)   NOT NULL CONSTRAINT DF_Boleto_Resend_Item_CreatedAt DEFAULT (SYSUTCDATETIME()),
        UpdatedAt       datetime2(3)   NOT NULL CONSTRAINT DF_Boleto_Resend_Item_UpdatedAt DEFAULT (SYSUTCDATETIME()),
        CONSTRAINT PK_Boleto_Resend_Item PRIMARY KEY CLUSTERED (ItemId),
        CONSTRAINT FK_Boleto_Resend_Item_Batch FOREIGN KEY (BatchId) REFERENCES dbo.Boleto_Resend_Batch (BatchId),
        CONSTRAINT UQ_Boleto_Resend_Item_Message UNIQUE (X_Id_Message)
    );
END;

IF COL_LENGTH('dbo.Boleto_Resend_Batch', 'DateKey') IS NULL
    ALTER TABLE dbo.Boleto_Resend_Batch ADD DateKey char(8) NULL;

IF COL_LENGTH('dbo.Boleto_Resend_Item', 'EmailReenvioId') IS NULL
    ALTER TABLE dbo.Boleto_Resend_Item ADD EmailReenvioId bigint NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Boleto_Resend_Batch_Wave' AND object_id = OBJECT_ID('dbo.Boleto_Resend_Batch'))
    CREATE INDEX IX_Boleto_Resend_Batch_Wave ON dbo.Boleto_Resend_Batch (Wave, Status);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Boleto_Resend_Batch_Wave_DateKey' AND object_id = OBJECT_ID('dbo.Boleto_Resend_Batch'))
    CREATE INDEX IX_Boleto_Resend_Batch_Wave_DateKey ON dbo.Boleto_Resend_Batch (Wave, DateKey);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Boleto_Resend_Item_Status' AND object_id = OBJECT_ID('dbo.Boleto_Resend_Item'))
    CREATE INDEX IX_Boleto_Resend_Item_Status ON dbo.Boleto_Resend_Item (Status, BatchId);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_Boleto_Resend_Item_DateKey' AND object_id = OBJECT_ID('dbo.Boleto_Resend_Item'))
    CREATE INDEX IX_Boleto_Resend_Item_DateKey ON dbo.Boleto_Resend_Item (DateKey, Status);",
            commandTimeout: 120,
            cancellationToken: ct));
    }

    private async Task<int> ParkPastDueBatchesAsync(
        SqlConnection conn,
        DateTime minDate,
        string minDateKey,
        CancellationToken ct)
    {
        return await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Boleto_Resend_Batch
   SET Status = 'Parked',
       LastError = 'Vencimento <= hoje; somente a partir de amanha.',
       UpdatedAt = SYSUTCDATETIME()
 WHERE Wave = @Wave
   AND Status IN ('Pending', 'Processing')
   AND (
        (DateKey IS NOT NULL AND DateKey < @MinDateKey)
        OR (DateKey IS NULL AND VencTo < @MinDate)
   );",
            new { _opt.Wave, MinDate = minDate, MinDateKey = minDateKey },
            commandTimeout: 60,
            cancellationToken: ct));
    }

    private async Task<int> CreateEligibleBatchesAsync(SqlConnection conn, DateTime minDate, CancellationToken ct)
    {
        return await conn.ExecuteAsync(new CommandDefinition($@"
;WITH Days AS (
    SELECT DISTINCT
        CONVERT(char(8), CAST(e.dtVencimento AS date), 112) AS DateKey,
        CAST(e.dtVencimento AS date) AS VencDate
    FROM dbo.Emails e WITH (NOLOCK)
    WHERE CAST(e.dtVencimento AS date) >= @MinDate
      AND e.StatusEnvio IN (11, 21, 22, 23)
      AND {BoletoFilter}
)
INSERT INTO dbo.Boleto_Resend_Batch
    (Wave, DateKey, VencFrom, VencTo, Status)
SELECT
    @Wave,
    d.DateKey,
    d.VencDate,
    d.VencDate,
    'Pending'
FROM Days d
WHERE NOT EXISTS (
    SELECT 1
    FROM dbo.Boleto_Resend_Batch b WITH (NOLOCK)
    WHERE b.Wave = @Wave
      AND b.DateKey = d.DateKey
);",
            new { MinDate = minDate, _opt.Wave },
            commandTimeout: 180,
            cancellationToken: ct));
    }

    private async Task<(int Taken, int Pending)> ProcessBatchAsync(SqlConnection conn, ResendBatch batch, CancellationToken ct)
    {
        log.LogInformation(
            "Processando lote {BatchId} Wave={Wave} DateKey={DateKey} {VencFrom:yyyy-MM-dd}..{VencTo:yyyy-MM-dd}.",
            batch.BatchId, batch.Wave, batch.DateKey ?? "(range)", batch.VencFrom, batch.VencTo);

        await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Boleto_Resend_Batch
   SET Status = 'Processing',
       UpdatedAt = SYSUTCDATETIME(),
       LastError = NULL
 WHERE BatchId = @BatchId;",
            new { batch.BatchId },
            cancellationToken: ct));

        var inserted = await conn.ExecuteAsync(new CommandDefinition($@"
INSERT INTO dbo.Boleto_Resend_Item
    (BatchId, X_Id_Message, XId_Num, dtVencimento, DateKey, Email, StatusOriginal, StatusCurrent, FilePath, Status)
SELECT
    @BatchId,
    e.X_Id_Message,
    e.XId_Num,
    e.dtVencimento,
    CONVERT(char(8), CAST(e.dtVencimento AS date), 112),
    ecCliente.email,
    e.StatusEnvio,
    e.StatusEnvio,
    ev.FilePath,
    'Pending'
FROM dbo.Emails e WITH (NOLOCK)
JOIN dbo.Email_Cliente ecCliente WITH (NOLOCK) ON ecCliente.Id = e.Email_Cliente_Id
OUTER APPLY (
    SELECT TOP 1 evx.FilePath
    FROM dbo.Email_Envio evx WITH (NOLOCK)
    WHERE evx.X_Id_Message = e.X_Id_Message
      AND evx.Status = 'Sent'
      AND evx.FilePath LIKE 'FILA/S/%'
    ORDER BY evx.Id DESC
) ev
WHERE CAST(e.dtVencimento AS date) >= @VencFrom
  AND CAST(e.dtVencimento AS date) <= @VencTo
  AND e.StatusEnvio IN (11, 21, 22, 23)
  AND {BoletoFilter}
  AND NOT EXISTS (
      SELECT 1
      FROM dbo.Boleto_Resend_Item i WITH (NOLOCK)
      WHERE i.X_Id_Message = e.X_Id_Message
  );",
            new { batch.BatchId, batch.VencFrom, batch.VencTo },
            commandTimeout: 180,
            cancellationToken: ct));

        if (inserted > 0)
            log.LogInformation("{Count} item(ns) incluidos no lote {BatchId}.", inserted, batch.BatchId);

        var items = (await conn.QueryAsync<ResendItem>(new CommandDefinition(@"
SELECT TOP (@BatchSize)
    ItemId, BatchId, X_Id_Message, XId_Num, dtVencimento AS DtVencimento,
    DateKey, Email, StatusOriginal, StatusCurrent, FilePath
FROM dbo.Boleto_Resend_Item WITH (READPAST)
WHERE BatchId = @BatchId
  AND Status = 'Pending'
ORDER BY DateKey, ItemId;",
            new { batch.BatchId, _opt.BatchSize },
            commandTimeout: 60,
            cancellationToken: ct))).ToList();

        if (items.Count > 0)
            await ProcessItemsAsync(conn, items, ct);

        var pending = await conn.ExecuteScalarAsync<int>(new CommandDefinition(@"
SELECT COUNT(1)
FROM dbo.Boleto_Resend_Item WITH (NOLOCK)
WHERE BatchId = @BatchId
  AND Status = 'Pending';",
            new { batch.BatchId },
            commandTimeout: 60,
            cancellationToken: ct));

        if (pending == 0)
        {
            await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Boleto_Resend_Batch
   SET Status = 'ResendCompleted',
       ResendCompletedAt = COALESCE(ResendCompletedAt, SYSUTCDATETIME()),
       UpdatedAt = SYSUTCDATETIME()
 WHERE BatchId = @BatchId;",
                new { batch.BatchId },
                commandTimeout: 30,
                cancellationToken: ct));
        }

        return (items.Count, pending);
    }

    private async Task ProcessItemsAsync(SqlConnection conn, List<ResendItem> items, CancellationToken ct)
    {
        var degree = Math.Clamp(_opt.MaxConcurrency, 1, 16);
        if (degree <= 1 || items.Count <= 1)
        {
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
            return;
        }

        using var gate = new SemaphoreSlim(degree);
        var tasks = items.Select(async item =>
        {
            await gate.WaitAsync(ct);
            try
            {
                await using var itemConn = await OpenSqlWithRetryAsync(ct);
                await ProcessItemAsync(itemConn, item, ct);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "[ERRO] Falha processando item {ItemId} ({XIdMessage}).", item.ItemId, item.X_Id_Message);
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(tasks);
    }

    private async Task ProcessItemAsync(SqlConnection conn, ResendItem item, CancellationToken ct)
    {
        var normalizedEmail = (item.Email ?? "").Trim();
        if (string.IsNullOrWhiteSpace(normalizedEmail))
        {
            await MarkItemAsync(conn, item.ItemId, "Skipped", "NoEmail", "Email vazio.", null, null, ct);
            return;
        }

        var live = await conn.QueryFirstOrDefaultAsync<LiveEmailRow>(new CommandDefinition(@"
SELECT TOP 1
    e.StatusEnvio,
    ev.FilePath,
    ev.SentAt
FROM dbo.Emails e WITH (NOLOCK)
OUTER APPLY (
    SELECT TOP 1 evx.FilePath, evx.SentAt
    FROM dbo.Email_Envio evx WITH (NOLOCK)
    WHERE evx.X_Id_Message = e.X_Id_Message
      AND evx.Status = 'Sent'
      AND evx.FilePath LIKE 'FILA/S/%'
    ORDER BY evx.Id DESC
) ev
WHERE e.X_Id_Message = @XIdMessage
  AND e.dtVencimento = @DtVencimento;",
            new { XIdMessage = item.X_Id_Message, item.DtVencimento },
            commandTimeout: 60,
            cancellationToken: ct));

        var currentStatus = live?.StatusEnvio;
        if (currentStatus is 12 or 13 or 14)
        {
            await MarkItemAsync(
                conn,
                item.ItemId,
                "Skipped",
                "AlreadyDelivered",
                $"StatusEnvio={currentStatus}; boleto ja entregue.",
                live?.FilePath,
                null,
                ct);
            return;
        }

        if (currentStatus is not (11 or 21 or 22 or 23))
        {
            await MarkItemAsync(
                conn,
                item.ItemId,
                "Skipped",
                "StatusChanged",
                $"StatusEnvio={currentStatus}; fora da lista 11/21/22/23.",
                live?.FilePath,
                null,
                ct);
            return;
        }

        var filePath = FirstNonEmpty(item.FilePath, live?.FilePath);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            await MarkItemAsync(conn, item.ItemId, "Skipped", "NoFilePath", "Email_Envio Sent com FILA/S/ nao encontrado.", null, null, ct);
            return;
        }

        if (_opt.ResendAfterHours > 0 && live?.SentAt is DateTimeOffset sentAt
            && sentAt.AddHours(_opt.ResendAfterHours) > DateTimeOffset.Now)
        {
            return;
        }

        var sg = await ResolveSendGridAsync(normalizedEmail, ct);
        if (!sg.CanResend)
        {
            await MarkItemAsync(conn, item.ItemId, "Skipped", sg.Action, sg.Reason, filePath, null, ct);
            return;
        }

        if (_opt.SkipIfAlreadyQueued)
        {
            var already = await conn.ExecuteScalarAsync<int>(new CommandDefinition(@"
SELECT COUNT(1)
FROM dbo.Email_Reenvio WITH (NOLOCK)
WHERE FilePath = @FilePath
  AND Status IN ('Pending', 'Processing', 'Sent', 'Skip');",
                new { FilePath = filePath },
                commandTimeout: 60,
                cancellationToken: ct));

            if (already > 0)
            {
                await MarkItemAsync(
                    conn,
                    item.ItemId,
                    "Skipped",
                    "AlreadyQueued",
                    "Ja existe reenvio (M5/D0/outra wave) para este FilePath; nao duplica.",
                    filePath,
                    null,
                    ct);
                return;
            }
        }

        if (_opt.DryRun)
        {
            await MarkItemAsync(conn, item.ItemId, "DryRun", sg.Action, sg.Reason, filePath, null, ct);
            return;
        }

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var upsert = await conn.QueryFirstAsync<int>(new CommandDefinition(@"
IF EXISTS (
    SELECT 1
    FROM dbo.Email_Reenvio WITH (UPDLOCK, HOLDLOCK)
    WHERE FilePath = @FilePath AND Wave = @Wave
)
BEGIN
    UPDATE dbo.Email_Reenvio
       SET Status = CASE WHEN Status IN ('Sent','Processing') THEN Status ELSE @Status END,
           X_Id_Message = COALESCE(NULLIF(X_Id_Message, ''), @XIdMessage),
           LastError = NULL,
           UpdatedAt = SYSDATETIME()
     WHERE FilePath = @FilePath
       AND Wave = @Wave
       AND Status NOT IN ('Sent','Processing');
    SELECT CASE WHEN @@ROWCOUNT > 0 THEN 2 ELSE 0 END;
END
ELSE
BEGIN
    INSERT INTO dbo.Email_Reenvio (DateKey, FilePath, X_Id_Message, Wave, Status, Attempts, LastError)
    VALUES (@DateKey, @FilePath, @XIdMessage, @Wave, @Status, 0, NULL);
    SELECT 1;
END",
                new
                {
                    DateKey = item.DateKey,
                    FilePath = filePath,
                    XIdMessage = item.X_Id_Message,
                    _opt.Wave,
                    Status = _opt.QueueStatus
                },
                transaction: tx,
                commandTimeout: 120,
                cancellationToken: ct));

            if (upsert == 0)
            {
                await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Boleto_Resend_Item
   SET Status = 'Skipped',
       SendGridAction = 'AlreadyQueued',
       SendGridReason = 'Email_Reenvio ja Sent/Processing nesta Wave.',
       FilePath = @FilePath,
       StatusCurrent = @StatusCurrent,
       UpdatedAt = SYSUTCDATETIME()
 WHERE ItemId = @ItemId;",
                    new { item.ItemId, FilePath = filePath, StatusCurrent = currentStatus },
                    transaction: tx,
                    commandTimeout: 60,
                    cancellationToken: ct));
                await tx.CommitAsync(ct);
                return;
            }

            var reenvioId = await conn.ExecuteScalarAsync<long?>(new CommandDefinition(@"
SELECT TOP 1 Id
FROM dbo.Email_Reenvio WITH (NOLOCK)
WHERE FilePath = @FilePath AND Wave = @Wave
ORDER BY Id DESC;",
                new { FilePath = filePath, _opt.Wave },
                transaction: tx,
                commandTimeout: 60,
                cancellationToken: ct));

            await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Boleto_Resend_Item
   SET Status = 'Queued',
       SendGridAction = @Action,
       SendGridReason = @Reason,
       FilePath = @FilePath,
       EmailReenvioId = @EmailReenvioId,
       StatusCurrent = @StatusCurrent,
       UpdatedAt = SYSUTCDATETIME()
 WHERE ItemId = @ItemId;",
                new
                {
                    item.ItemId,
                    sg.Action,
                    sg.Reason,
                    FilePath = filePath,
                    EmailReenvioId = reenvioId,
                    StatusCurrent = currentStatus
                },
                transaction: tx,
                commandTimeout: 60,
                cancellationToken: ct));

            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    private async Task<SendGridDecision> ResolveSendGridAsync(string email, CancellationToken ct)
    {
        if (_emailCache.TryGetValue(email, out var cached))
            return cached;

        var decision = await sendGrid.CheckAsync(
            email,
            _opt.RemoveSendGridBlocks,
            _opt.RemoveTemporaryBounces,
            _opt.DryRun,
            ct);

        _emailCache[email] = decision;
        return decision;
    }

    private static string? FirstNonEmpty(string? a, string? b)
        => !string.IsNullOrWhiteSpace(a) ? a : (!string.IsNullOrWhiteSpace(b) ? b : null);

    private static Task MarkItemAsync(
        SqlConnection conn,
        long itemId,
        string status,
        string? action,
        string? reason,
        string? filePath,
        long? emailReenvioId,
        CancellationToken ct)
    {
        return conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Boleto_Resend_Item
   SET Status = @Status,
       SendGridAction = @Action,
       SendGridReason = @Reason,
       FilePath = COALESCE(@FilePath, FilePath),
       EmailReenvioId = COALESCE(@EmailReenvioId, EmailReenvioId),
       UpdatedAt = SYSUTCDATETIME()
 WHERE ItemId = @ItemId;",
            new
            {
                ItemId = itemId,
                Status = status,
                Action = action,
                Reason = reason,
                FilePath = filePath,
                EmailReenvioId = emailReenvioId
            },
            cancellationToken: ct));
    }

    private static Task<int> CloseAlreadyDeliveredItemsAsync(
        SqlConnection conn,
        string minDateKey,
        CancellationToken ct)
    {
        return conn.ExecuteAsync(new CommandDefinition(@"
UPDATE i
   SET Status = 'Skipped',
       SendGridAction = 'AlreadyDelivered',
       SendGridReason = 'StatusEnvio entregue/aberto/clicou; reenvio nao aplicavel.',
       StatusCurrent = e.StatusEnvio,
       UpdatedAt = SYSUTCDATETIME()
FROM dbo.Boleto_Resend_Item i
JOIN dbo.Emails e ON e.X_Id_Message = i.X_Id_Message AND e.dtVencimento = i.dtVencimento
WHERE i.Status IN ('Pending', 'Queued', 'DryRun')
  AND i.DateKey >= @MinDateKey
  AND e.StatusEnvio IN (12, 13, 14);",
            new { MinDateKey = minDateKey },
            commandTimeout: 120,
            cancellationToken: ct));
    }
}

sealed class SendGridSuppressionClient(HttpClient http, ILogger<SendGridSuppressionClient> log)
{
    public async Task<SendGridDecision> CheckAsync(
        string email,
        bool removeBlocks,
        bool removeTemporaryBounces,
        bool dryRun,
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

                if (dryRun)
                    return new SendGridDecision(true, "TemporaryBounceWouldRemove", reason);

                var removed = await DeleteAsync($"suppression/bounces/{Uri.EscapeDataString(email)}", ct);
                return removed
                    ? new SendGridDecision(true, "TemporaryBounceRemoved", reason)
                    : new SendGridDecision(false, "TemporaryBounceRemoveFailed", reason);
            }

            return new SendGridDecision(false, "HardBounceSuppressed", reason);
        }

        if (await ExistsAsync($"suppression/invalid_emails/{Uri.EscapeDataString(email)}", ct))
            return new SendGridDecision(false, "InvalidEmailSuppressed", "Email encontrado em invalid emails do SendGrid.");

        if (await ExistsAsync($"suppression/spam_reports/{Uri.EscapeDataString(email)}", ct))
            return new SendGridDecision(false, "SpamReportSuppressed", "Email encontrado em spam reports do SendGrid.");

        if (await ExistsAsync($"asm/suppressions/global/{Uri.EscapeDataString(email)}", ct))
            return new SendGridDecision(false, "GlobalUnsubscribe", "Email encontrado em global unsubscribe do SendGrid.");

        if (await ExistsAsync($"suppression/blocks/{Uri.EscapeDataString(email)}", ct))
        {
            if (!removeBlocks)
                return new SendGridDecision(false, "BlockSuppressed", "Email encontrado em blocks do SendGrid.");

            if (dryRun)
                return new SendGridDecision(true, "BlockWouldRemove", "Block presente; DryRun nao remove.");

            var removed = await DeleteAsync($"suppression/blocks/{Uri.EscapeDataString(email)}", ct);
            return removed
                ? new SendGridDecision(true, "BlockRemoved", "Block removido no SendGrid antes do reenvio.")
                : new SendGridDecision(false, "BlockRemoveFailed", "Nao foi possivel remover block no SendGrid.");
        }

        return new SendGridDecision(false, "NotOnSuppression", "Fora de block e bounce temporario; reenvio de boleto nao autorizado.");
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
            log.LogWarning("Falha consultando SendGrid {Path}: {StatusCode}", path, (int)response.StatusCode);
            return new SendGridBounce(email, null, "SendGrid bounce lookup failed.", null);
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
            log.LogWarning(ex, "Falha interpretando bounce do SendGrid.");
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

        log.LogWarning("Falha consultando SendGrid {Path}: {StatusCode}", path, (int)response.StatusCode);
        return true;
    }

    private async Task<bool> DeleteAsync(string path, CancellationToken ct)
    {
        using var response = await http.DeleteAsync(path, ct);
        if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound)
            return true;

        log.LogWarning("Falha removendo SendGrid {Path}: {StatusCode}", path, (int)response.StatusCode);
        return false;
    }
}

sealed record SendGridDecision(bool CanResend, string Action, string Reason);
sealed record SendGridBounce(string? Email, long? Created, string? Reason, string? Status);

sealed class BoletoResendOptions
{
    public int PollMinutes { get; set; } = 15;
    public DateTime StartDate { get; set; } = new(2026, 9, 1);
    public int ResendAfterHours { get; set; } = 24;
    public int BatchSize { get; set; } = 1000;
    public int MaxConcurrency { get; set; } = 8;
    public string Wave { get; set; } = "SG0901";
    public string QueueStatus { get; set; } = "Pending";
    public bool RemoveSendGridBlocks { get; set; } = true;
    public bool RemoveTemporaryBounces { get; set; } = true;
    public bool SkipIfAlreadyQueued { get; set; } = true;
    public bool DryRun { get; set; } = true;
}

sealed class ResendBatch
{
    public long BatchId { get; set; }
    public string Wave { get; set; } = "";
    public string? DateKey { get; set; }
    public DateTime VencFrom { get; set; }
    public DateTime VencTo { get; set; }
    public string Status { get; set; } = "";
}

sealed class ResendItem
{
    public long ItemId { get; set; }
    public long BatchId { get; set; }
    public string X_Id_Message { get; set; } = "";
    public long? XId_Num { get; set; }
    public DateTime DtVencimento { get; set; }
    public string DateKey { get; set; } = "";
    public string? Email { get; set; }
    public int StatusOriginal { get; set; }
    public int? StatusCurrent { get; set; }
    public string? FilePath { get; set; }
}

sealed class LiveEmailRow
{
    public int StatusEnvio { get; set; }
    public string? FilePath { get; set; }
    public DateTimeOffset? SentAt { get; set; }
}
