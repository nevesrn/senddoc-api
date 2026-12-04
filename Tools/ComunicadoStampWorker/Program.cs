using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using SendDoc.Api.Services.ComunicadosEspeciaisImport;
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
    options.ServiceName = "SendDoc Comunicado Stamp Worker";
});
builder.Services.AddSingleton<IWebHostEnvironment>(new WorkerWebHostEnvironment
{
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
});
builder.Services.AddSingleton<ComunicadosEspeciaisSerproStamper>();
builder.Services.AddSingleton<ComunicadosEspeciaisEmailQueuePublisher>();
builder.Services.AddSingleton<ComunicadosEspeciaisStampRowProcessor>();
builder.Services.Configure<StampWorkerOptions>(builder.Configuration.GetSection("ComunicadosEspeciaisStamp"));
builder.Services.AddHostedService<StampWorker>();

await builder.Build().RunAsync();

sealed class StampWorker(
    IConfiguration cfg,
    IOptions<StampWorkerOptions> options,
    ComunicadosEspeciaisSerproStamper stamper,
    ComunicadosEspeciaisStampRowProcessor processor,
    ILogger<StampWorker> log) : BackgroundService
{
    private readonly StampWorkerOptions _opt = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!processor.IsConfigured)
        {
            log.LogError(
                "[ERRO] ComunicadoStampWorker nao configurado. Verifique SQL, AzureStorage, Serpro e fila e-mail. CertPath={CertPath}",
                stamper.ResolvedCertPath);
        }
        else
        {
            log.LogInformation(
                "[OK] Stamp worker iniciado. PollSeconds={PollSeconds}, BatchSize={BatchSize}, DryRun={DryRun}, CertPath={CertPath}",
                _opt.PollSeconds,
                _opt.BatchSize,
                _opt.DryRun,
                stamper.ResolvedCertPath);
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            await RunOnceSafeAsync(stoppingToken);

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(5, _opt.PollSeconds)), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        log.LogInformation("[OK] Stamp worker encerrado.");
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
            log.LogError(ex, "[ERRO] Falha no ciclo do stamp worker.");
        }
    }

    private async Task RunOnceAsync(CancellationToken ct)
    {
        if (!processor.IsConfigured)
            return;

        var connStr = cfg.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connStr))
            throw new InvalidOperationException("ConnectionStrings:DefaultConnection nao configurada.");

        await using var conn = new SqlConnection(connStr);
        var batchSize = Math.Max(1, _opt.BatchSize);
        var rows = (await conn.QueryAsync<PendingStampRegistroRow>(new CommandDefinition(@"
SELECT TOP (@BatchSize)
       r.RegistroId,
       r.LoteId,
       r.Codigo,
       l.Tipo,
       r.CurrentContactStep,
       r.Email,
       r.Email2,
       r.Email3,
       r.Whatsapp1,
       r.Whatsapp2
  FROM dbo.ComunicadoEspecial_Registro r WITH (READPAST, UPDLOCK, ROWLOCK)
 INNER JOIN dbo.ComunicadoEspecial_Lote l ON l.LoteId = r.LoteId
 WHERE r.Status = @PendingStamp
 ORDER BY r.RegistroId;",
            new
            {
                BatchSize = batchSize,
                PendingStamp = ComunicadoEspecialContactSequence.StatusPendingStamp
            },
            cancellationToken: ct))).ToList();

        if (rows.Count == 0)
            return;

        log.LogInformation("[OK] {Count} registro(s) PendingStamp na fila.", rows.Count);

        var ok = 0;
        var fail = 0;
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (_opt.DryRun)
            {
                log.LogInformation("[DRY-RUN] RegistroId={RegistroId} Codigo={Codigo}", row.RegistroId, row.Codigo);
                continue;
            }

            try
            {
                var finalized = await processor.TryFinalizeRegistroAsync(row, ct);
                if (finalized)
                {
                    ok++;
                    log.LogInformation("[OK] Carimbado RegistroId={RegistroId} Codigo={Codigo}", row.RegistroId, row.Codigo);
                }
                else
                {
                    log.LogWarning("[SKIP] RegistroId={RegistroId} ja processado.", row.RegistroId);
                }
            }
            catch (Exception ex)
            {
                fail++;
                log.LogError(ex, "[ERRO] Falha ao carimbar RegistroId={RegistroId} Codigo={Codigo}", row.RegistroId, row.Codigo);
            }

            if (_opt.DelayBetweenRowsMs > 0)
            {
                try
                {
                    await Task.Delay(_opt.DelayBetweenRowsMs, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
            }
        }

        if (!_opt.DryRun)
            log.LogInformation("[OK] Ciclo stamp: ok={Ok}, fail={Fail}.", ok, fail);
    }
}

sealed class StampWorkerOptions
{
    public int PollSeconds { get; set; } = 30;
    public int BatchSize { get; set; } = 10;
    public int DelayBetweenRowsMs { get; set; } = 500;
    public bool DryRun { get; set; }
}

sealed class WorkerWebHostEnvironment : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "ComunicadoStampWorker";
    public IFileProvider ContentRootFileProvider { get; set; } = null!;
    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
    public string EnvironmentName { get; set; } = "Production";
    public IFileProvider WebRootFileProvider { get; set; } = null!;
    public string WebRootPath { get; set; } = AppContext.BaseDirectory;
}
