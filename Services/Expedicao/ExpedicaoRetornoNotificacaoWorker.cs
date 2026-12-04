using Microsoft.Extensions.Hosting;

namespace SendDoc.Api.Services.Expedicao;

public sealed class ExpedicaoRetornoNotificacaoWorker : BackgroundService
{
    private readonly IConfiguration _cfg;
    private readonly ILogger<ExpedicaoRetornoNotificacaoWorker> _log;

    public ExpedicaoRetornoNotificacaoWorker(IConfiguration cfg, ILogger<ExpedicaoRetornoNotificacaoWorker> log)
    {
        _cfg = cfg;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(45), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var esperouFila = false;
            try
            {
                var lote = await ExpedicaoRetornoNotificacaoBaixa.ExecutarAsync(_cfg, stoppingToken);
                if (lote.Consultados > 0)
                {
                    _log.LogInformation(
                        "Retorno notificacao: consultados {Consultados}, gravados {Gravados}, pendentes {Pendentes}",
                        lote.Consultados, lote.Gravados, lote.Pendentes);
                }

                esperouFila = lote.Pendentes > 0;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Falha ao baixar retorno de notificacao");
            }

            var minutos = Math.Max(1, _cfg.GetValue("CorreiosSgd:IntervaloMinutos", 5));
            var espera = esperouFila ? TimeSpan.FromSeconds(20) : TimeSpan.FromMinutes(minutos);
            try
            {
                await Task.Delay(espera, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
