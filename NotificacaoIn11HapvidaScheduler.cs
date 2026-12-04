using SendDoc.Api.Services;

public sealed class NotificacaoIn11HapvidaScheduler : BackgroundService
{
    private readonly IServiceProvider _sp;
    private readonly NotificacaoIn11HapvidaOptions _opt;
    private readonly ILogger<NotificacaoIn11HapvidaScheduler> _log;

    public NotificacaoIn11HapvidaScheduler(
        IServiceProvider sp,
        Microsoft.Extensions.Options.IOptions<NotificacaoIn11HapvidaOptions> options,
        ILogger<NotificacaoIn11HapvidaScheduler> log)
    {
        _sp = sp;
        _opt = options.Value;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_opt.Enabled)
        {
            _log.LogInformation("NotificacaoIn11HapvidaScheduler desabilitado.");
            return;
        }

        await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _sp.CreateScope();
                var svc = scope.ServiceProvider.GetRequiredService<INotificacaoIn11HapvidaService>();
                var (processed, sent, errors) = await svc.ProcessPendingAsync(stoppingToken);
                if (processed > 0)
                {
                    _log.LogInformation(
                        "IN11 Hapvida fila: processados={Processed} enviados={Sent} erros={Errors}",
                        processed, sent, errors);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _log.LogError(ex, "IN11 Hapvida scheduler falhou");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(15, _opt.PollSeconds)), stoppingToken);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }
    }
}
