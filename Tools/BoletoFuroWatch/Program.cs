using System.Data;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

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
    options.ServiceName = "SendDoc Boleto Furo Watch";
});
builder.Services.AddHostedService<BoletoFuroWatchWorker>();
await builder.Build().RunAsync();

sealed class BoletoFuroWatchWorker(IConfiguration cfg, ILogger<BoletoFuroWatchWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var poll = Math.Max(5, cfg.GetValue("BoletoFuro:PollMinutes", 60));
        log.LogInformation("[OK] Worker iniciado. PollMinutes={Poll} DaysBefore={Days}", poll, cfg.GetValue("BoletoFuro:DaysBefore", 8));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "[ERRO] Falha no ciclo do BoletoFuroWatch.");
                WriteHeartbeat(abertos: null, alvo: null, ok: false, erro: ex.GetType().Name);
            }

            log.LogInformation("[OK] Ciclo concluido. Aguardando {Poll} min.", poll);
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(poll), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        log.LogInformation("[OK] Worker encerrado.");
    }

    async Task RunOnceAsync(CancellationToken ct)
    {
        var ini = cfg.GetValue("BoletoFuro:StartDate", new DateTime(2026, 9, 1)).Date;
        var days = cfg.GetValue("BoletoFuro:DaysBefore", 8);
        var vencAte = DateTime.Today.AddDays(days);
        var fimExcl = vencAte.AddDays(1);
        var cs = cfg.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(cs))
            throw new InvalidOperationException("DefaultConnection ausente. Use appsettings.local.json no 101.");

        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);

        await using (var drop = new SqlCommand("IF OBJECT_ID('tempdb..#em') IS NOT NULL DROP TABLE #em;", cn))
            await drop.ExecuteNonQueryAsync(ct);

        await using (var create = new SqlCommand("""
            CREATE TABLE #em (
                xid varchar(20) COLLATE database_default NOT NULL,
                dtEnvio datetime NULL,
                dtVencimento datetime NULL,
                StatusEnvio int NULL,
                Arquivo_id int NULL,
                DateKeyVenc char(8) NOT NULL,
                DateKeyEnvio char(8) NULL
            );
            """, cn))
            await create.ExecuteNonQueryAsync(ct);

        await using (var ins = new SqlCommand("""
            INSERT INTO #em (xid, dtEnvio, dtVencimento, StatusEnvio, Arquivo_id, DateKeyVenc, DateKeyEnvio)
            SELECT
                LTRIM(RTRIM(e.X_Id_Message)),
                e.dtEnvio,
                e.dtVencimento,
                e.StatusEnvio,
                e.Arquivo_id,
                CONVERT(char(8), e.dtVencimento, 112),
                CONVERT(char(8), e.dtEnvio, 112)
              FROM dbo.Emails e WITH (NOLOCK)
             WHERE e.dtVencimento >= @ini AND e.dtVencimento < @fim
               AND e.X_Id_Message IS NOT NULL
               AND LTRIM(RTRIM(e.X_Id_Message)) <> '';
            CREATE CLUSTERED INDEX IX_em ON #em (DateKeyVenc, xid);
            """, cn) { CommandTimeout = 180 })
        {
            ins.Parameters.AddWithValue("@ini", ini);
            ins.Parameters.AddWithValue("@fim", fimExcl);
            await ins.ExecuteNonQueryAsync(ct);
        }

        var abertos = await cn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*)
              FROM #em e
              LEFT JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = e.Arquivo_id
              LEFT JOIN dbo.Email_Envio ev WITH (NOLOCK)
                     ON ev.DateKey = e.DateKeyVenc AND ev.X_Id_Message = e.xid
              LEFT JOIN dbo.Email_Envio ev2 WITH (NOLOCK)
                     ON ev2.DateKey = e.DateKeyEnvio AND ev2.X_Id_Message = e.xid AND ev.X_Id_Message IS NULL
             WHERE ev.X_Id_Message IS NULL AND ev2.X_Id_Message IS NULL
               AND ea.Arquivo_Nome LIKE N'%[_]EMAIL.TXT'
               AND ea.Arquivo_Nome NOT LIKE N'NT.%'
            """, commandTimeout: 180, cancellationToken: ct));

        var alvo = vencAte.ToString("yyyy-MM-dd");
        log.LogInformation("[OK] Furos abertos={Abertos} alvoD8={Alvo} start={Start:yyyy-MM-dd}", abertos, alvo, ini);
        if (abertos > 0)
            log.LogWarning("[ALERTA] {Abertos} boleto(s) EMAIL sem Email_Envio ate vencimento {Alvo}. Ver portal /hapvida-boletos/erros-envio", abertos, alvo);

        WriteHeartbeat(abertos, alvo, ok: true, erro: null);
    }

    void WriteHeartbeat(int? abertos, string? alvo, bool ok, string? erro)
    {
        var path = cfg["BoletoFuro:HeartbeatPath"]
                   ?? Path.Combine(AppContext.BaseDirectory, "heartbeat.json");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
            var payload = JsonSerializer.Serialize(new
            {
                utc = DateTimeOffset.UtcNow.ToString("o"),
                service = "SendDocBoletoFuroWatch",
                ok,
                abertos,
                alvoVencimento = alvo,
                erro
            });
            File.WriteAllText(path, payload);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Nao gravou heartbeat em {Path}", path);
        }
    }
}
