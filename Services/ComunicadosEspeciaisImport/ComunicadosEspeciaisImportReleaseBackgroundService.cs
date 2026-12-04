namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

public sealed class ComunicadosEspeciaisImportReleaseBackgroundService : BackgroundService
{
    private readonly IServiceProvider _sp;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ComunicadosEspeciaisImportReleaseBackgroundService> _log;

    public ComunicadosEspeciaisImportReleaseBackgroundService(
        IServiceProvider sp,
        IConfiguration configuration,
        ILogger<ComunicadosEspeciaisImportReleaseBackgroundService> log)
    {
        _sp = sp;
        _configuration = configuration;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pollSeconds = Math.Clamp(_configuration.GetValue("ComunicadosEspeciaisImport:ReleasePollSeconds", 3), 1, 60);
        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _sp.CreateScope();
                var releaseSvc = scope.ServiceProvider.GetRequiredService<ComunicadosEspeciaisImportReleaseService>();
                var draftId = await releaseSvc.PickNextQueuedReleaseAsync(stoppingToken);
                if (draftId is null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(pollSeconds), stoppingToken);
                    continue;
                }

                _log.LogInformation("Comunicados import release: iniciando draft {DraftId}", draftId);
                var (result, errors) = await releaseSvc.ProcessQueuedReleaseAsync(draftId.Value, stoppingToken);
                if (result is not null)
                {
                    _log.LogInformation(
                        "Comunicados import release: draft {DraftId} concluido lote={LoteId} registros={Count}",
                        draftId, result.LoteId, result.RegistrosGerados);
                }
                else
                {
                    _log.LogWarning(
                        "Comunicados import release: draft {DraftId} falhou: {Errors}",
                        draftId, string.Join("; ", errors));
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Comunicados import release: erro no worker");
                await Task.Delay(TimeSpan.FromSeconds(pollSeconds), stoppingToken);
            }
        }
    }
}
