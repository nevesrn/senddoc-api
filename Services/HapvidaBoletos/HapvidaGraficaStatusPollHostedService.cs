using Microsoft.Extensions.Options;

namespace SendDoc.Api.Services.HapvidaBoletos;

/// <summary>
/// Consulta a API Hapvida GET /retorno-grafica/status das remessas PF/BE
/// ainda nao aprovadas que tem PDF Pendente. Nao reenvia PDF.
/// </summary>
public sealed class HapvidaGraficaStatusPollHostedService : BackgroundService
{
    private readonly IServiceProvider _sp;
    private readonly HapvidaGraficaOptions _opt;
    private readonly ILogger<HapvidaGraficaStatusPollHostedService> _log;

    public HapvidaGraficaStatusPollHostedService(
        IServiceProvider sp,
        IOptions<HapvidaGraficaOptions> options,
        ILogger<HapvidaGraficaStatusPollHostedService> log)
    {
        _sp = sp;
        _opt = options.Value;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_opt.StatusPollEnabled)
        {
            _log.LogInformation("HapvidaGraficaStatusPoll desabilitado (StatusPollEnabled=false).");
            return;
        }

        if (!_opt.IsConfigured)
        {
            _log.LogInformation("HapvidaGraficaStatusPoll ignorado: HapvidaGrafica nao configurada.");
            return;
        }

        var minutes = Math.Max(2, _opt.StatusPollMinutes);
        var max = Math.Max(1, _opt.StatusPollMaxPerRound);
        _log.LogInformation(
            "HapvidaGraficaStatusPoll iniciado. Intervalo={Minutes} min MaxPerRound={Max}",
            minutes, max);

        try
        {
            await Task.Delay(TimeSpan.FromSeconds(45), stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _sp.CreateScope();
                var svc = scope.ServiceProvider.GetRequiredService<IHapvidaRemessaAprovacaoService>();
                var result = await svc.SincronizarPendentesConferenciaAsync(max, stoppingToken);
                var total = ReadInt(result, "total");
                var ok = ReadInt(result, "sucesso");
                var falhas = ReadInt(result, "falhas");
                if (total > 0)
                {
                    _log.LogInformation(
                        "HapvidaGraficaStatusPoll: consultadas={Total} ok={Ok} falhas={Falhas}",
                        total, ok, falhas);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "HapvidaGraficaStatusPoll falhou.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromMinutes(minutes), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private static int ReadInt(object result, string name)
    {
        var prop = result.GetType().GetProperty(name);
        if (prop?.GetValue(result) is int i) return i;
        return 0;
    }
}
