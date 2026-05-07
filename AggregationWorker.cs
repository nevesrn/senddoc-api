using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;

public class AggregationWorker : BackgroundService
{
    private readonly ILogger<AggregationWorker> _log;
    private readonly IConfiguration _cfg;

    public AggregationWorker(ILogger<AggregationWorker> log, IConfiguration cfg)
    {
        _log = log; _cfg = cfg;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var connStr = _cfg.GetConnectionString("DefaultConnection");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // 1) Incremental a cada 5 minutos
                await RunIncremental(connStr, stoppingToken);

                // 2) Se estiver entre 03:15 e 03:30, roda rebuild janela (uma única vez)
                var now = DateTime.Now; // use TZ do servidor/App Service
                if (now.Hour == 3 && now.Minute >= 15 && now.Minute < 30)
                {
                    await RunWindow(connStr, stoppingToken);
                }
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Aggregation loop failed");
            }

            await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
        }
    }

    private async Task RunIncremental(string connStr, CancellationToken ct)
    {
        try
        {
            using var cn = new SqlConnection(connStr);
            await cn.ExecuteAsync(new CommandDefinition(
                "dbo.RebuildAggregates_Incremental",
                commandType: CommandType.StoredProcedure,
                cancellationToken: ct));
            _log.LogInformation("Incremental aggregates OK at {ts}", DateTimeOffset.Now);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Incremental aggregates failed");
        }
    }

    private static DateTime _lastWindowRun = DateTime.MinValue;

    private async Task RunWindow(string connStr, CancellationToken ct)
    {
        // Evita rodar várias vezes na janela de 15 min
        if ((DateTime.Now - _lastWindowRun) < TimeSpan.FromHours(1))
            return;

        try
        {
            using var cn = new SqlConnection(connStr);
            await cn.ExecuteAsync(new CommandDefinition(
                "dbo.RebuildAggregates_Window30",
                commandType: CommandType.StoredProcedure,
                cancellationToken: ct));
            _lastWindowRun = DateTime.Now;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Window (30d) rebuild failed");
        }
    }
}
