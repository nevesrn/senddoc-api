using Microsoft.Extensions.Hosting;

namespace SendDoc.Api.Services.Expedicao;

public sealed class ExpedicaoArWorker : BackgroundService
{
    private readonly IConfiguration _cfg;
    private readonly ILogger<ExpedicaoArWorker> _log;

    public ExpedicaoArWorker(IConfiguration cfg, ILogger<ExpedicaoArWorker> log)
    {
        _cfg = cfg;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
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
                var lote = await ExpedicaoArAtualizacao.ExecutarAsync(_cfg, "", stoppingToken);
                if (lote.Consultados > 0)
                {
                    _log.LogInformation(
                        "AR expedicao: consultados {Consultados}, imagens {Imagens}, pendentes {Pendentes}",
                        lote.Consultados, lote.ComImagem, lote.Pendentes);
                }

                esperouFila = lote.Pendentes > 0;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Falha ao atualizar status de AR da expedicao");
            }

            var espera = esperouFila ? TimeSpan.FromSeconds(20) : Intervalo();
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

    private TimeSpan Intervalo()
    {
        var minutos = _cfg.GetValue("CorreiosSgd:IntervaloMinutos", 5);
        if (minutos < 1)
            minutos = 5;
        return TimeSpan.FromMinutes(minutos);
    }
}
