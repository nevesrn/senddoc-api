using SendDoc.Api.Services.Telegramas;

namespace SendDoc.Api;

public sealed class TelegramaWhatsAppReconcileHostedService : BackgroundService
{
    private readonly IServiceProvider _sp;
    private readonly ILogger<TelegramaWhatsAppReconcileHostedService> _log;

    public TelegramaWhatsAppReconcileHostedService(
        IServiceProvider sp,
        ILogger<TelegramaWhatsAppReconcileHostedService> log)
    {
        _sp = sp;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _sp.CreateScope();
                var cfg = scope.ServiceProvider.GetRequiredService<IConfiguration>();
                if (!cfg.GetValue("Telegrama:ReconcileWhatsAppEnabled", true))
                {
                    await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken);
                    continue;
                }

                var svc = scope.ServiceProvider.GetRequiredService<TelegramaWhatsAppInboundService>();
                var sent = await svc.ReconcilePendingAsync(stoppingToken);
                if (sent > 0)
                    _log.LogInformation("Telegrama WhatsApp reconcile enviou {Sent} carta(s) apos ACEITO.", sent);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Telegrama WhatsApp reconcile falhou.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
