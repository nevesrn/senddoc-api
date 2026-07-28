using System;
using System.Threading;
using System.Threading.Tasks;
using System.Data;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Data.SqlClient;
using Dapper;

public sealed class AggregationScheduler : BackgroundService
{
    private readonly IConfiguration _cfg;
    private readonly TimeSpan _incrementalPeriod;   // ex.: 5 min
    private readonly TimeSpan _fullAt;              // ex.: 02:30
    private readonly SemaphoreSlim _gate = new(1,1);

    public AggregationScheduler(IConfiguration cfg)
    {
        _cfg = cfg;

        // Pode ler de appsettings.json (veja exemplo abaixo)
        var incMin = _cfg.GetValue<int?>("Aggregation:IncrementalMinutes") ?? 5;
        _incrementalPeriod = TimeSpan.FromMinutes(incMin);

        // formato HH:mm
        var fullAtStr = _cfg.GetValue<string>("Aggregation:FullRebuildAt") ?? "02:30";
        if (!TimeSpan.TryParse(fullAtStr, out _fullAt))
            _fullAt = new TimeSpan(2, 30, 0);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Loop principal
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = DateTime.Now;
            var shouldFull = IsTimeForFull(now);

            if (shouldFull)
                _ = RunFullRebuild(stoppingToken);  // dispara e não bloqueia o timer

            // sempre roda incremental periodicamente
            _ = RunIncremental(stoppingToken);

            // espera até a próxima janela incremental
            try
            {
                await Task.Delay(_incrementalPeriod, stoppingToken);
            }
            catch (TaskCanceledException) { }
        }
    }

    private bool _fullRanToday = false;

    private bool IsTimeForFull(DateTime now)
    {
        var todayFull = new DateTime(now.Year, now.Month, now.Day).Add(_fullAt);

        if (now >= todayFull && !_fullRanToday)
        {
            _fullRanToday = true;
            return true;
        }

        // Reset flag após meia-noite
        if (now.TimeOfDay.TotalMinutes < 5) _fullRanToday = false;

        return false;
    }

    private async Task RunIncremental(CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct)) return; // evita sobreposição
        try
        {
            var cs = _cfg.GetConnectionString("DefaultConnection");
            using var cn = new SqlConnection(cs);
            await cn.OpenAsync(ct);

            var cmd = new CommandDefinition("dbo.RebuildAggregates_Incremental",
                commandType: CommandType.StoredProcedure,
                commandTimeout: 1800, cancellationToken: ct);

            await cn.ExecuteAsync(cmd);
        }
        catch
        {
            // TODO: log
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RunFullRebuild(CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct)) return; // se incremental estiver rodando, aguarda próxima janela
        try
        {
            var cs = _cfg.GetConnectionString("DefaultConnection");
            using var cn = new SqlConnection(cs);
            await cn.OpenAsync(ct);

            var cmd = new CommandDefinition("dbo.RebuildAggregates_Window30",
                commandType: CommandType.StoredProcedure,
                commandTimeout: 3600, cancellationToken: ct);

            await cn.ExecuteAsync(cmd);
        }
        catch
        {
            // TODO: log
        }
        finally
        {
            _gate.Release();
        }
    }
}
