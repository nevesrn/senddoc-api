using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;

public sealed class NotificacaoStatusScheduler : BackgroundService
{
    private readonly IConfiguration _cfg;
    private readonly ILogger<NotificacaoStatusScheduler> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeSpan _period;
    private readonly DateTime _dtInicio = new(2026, 4, 29);

    public NotificacaoStatusScheduler(IConfiguration cfg, ILogger<NotificacaoStatusScheduler> log)
    {
        _cfg = cfg;
        _log = log;
        var minutes = _cfg.GetValue<int?>("NotificacaoStatus:RefreshMinutes") ?? 3;
        _period = TimeSpan.FromMinutes(Math.Max(1, minutes));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            await RunRefresh(fullRefresh: false, stoppingToken);
            try
            {
                await Task.Delay(_period, stoppingToken);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }
    }

    public async Task RunRefresh(bool fullRefresh, CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct))
            return;

        try
        {
            var cs = _cfg.GetConnectionString("DefaultConnection");
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync(ct);

            var rows = await cn.ExecuteScalarAsync<int>(new CommandDefinition(
                "dbo.RebuildNotificacao_Arquivo_Status",
                new { DtInicio = _dtInicio.Date, FullRefresh = fullRefresh ? 1 : 0 },
                commandType: CommandType.StoredProcedure,
                commandTimeout: 600,
                cancellationToken: ct));

            _log.LogInformation(
                "Notificacao arquivo status {Kind} OK — {Rows} row(s) at {Ts}",
                fullRefresh ? "full" : "incremental",
                rows,
                DateTimeOffset.Now);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Notificacao arquivo status refresh failed");
        }
        finally
        {
            _gate.Release();
        }
    }
}
