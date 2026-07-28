using System.Diagnostics;
using System.Net.Http.Headers;

namespace SendDoc.Api.Services.ComunicadosEspeciaisSequence;

public sealed record WhatsAppHealthResult(bool IsHealthy, string Message, bool EvolutionOpen, bool MonitorProcessRunning);

/// <summary>Verifica Evolution API e processo WhatsAppEnvioMonitor antes de envio automatico.</summary>
public static class ComunicadoEspecialWhatsAppHealthCheck
{
    public static async Task<WhatsAppHealthResult> CheckAsync(IConfiguration cfg, CancellationToken ct = default)
    {
        var evolutionOpen = await CheckEvolutionOpenAsync(cfg, ct);
        var monitorRunning = CheckMonitorProcessRunning(cfg);

        if (evolutionOpen)
            return new WhatsAppHealthResult(true, "Evolution API disponivel.", true, monitorRunning);

        var parts = new List<string> { "Evolution API indisponivel ou instancia fechada" };
        if (!monitorRunning)
            parts.Add("WhatsAppEnvioMonitor nao esta em execucao (opcional)");

        return new WhatsAppHealthResult(false, string.Join("; ", parts), false, monitorRunning);
    }

    public static async Task<bool> CheckEvolutionOpenAsync(IConfiguration cfg, CancellationToken ct)
    {
        var baseUrl = cfg["Evolution:BaseUrl"]?.TrimEnd('/');
        var apiKey = cfg["Evolution:ApiKey"];
        var instance = cfg["Evolution:Instance"];
        var healthUrl = cfg["ComunicadosEspeciaisSequence:EvolutionHealthUrl"];

        if (!string.IsNullOrWhiteSpace(healthUrl))
        {
            try
            {
                using var client = CreateClient(apiKey);
                using var response = await client.GetAsync(healthUrl, ct);
                if (!response.IsSuccessStatusCode)
                    return false;
                var body = await response.Content.ReadAsStringAsync(ct);
                var expected = cfg["ComunicadosEspeciaisSequence:EvolutionHealthExpectedText"] ?? "open";
                return body.Contains(expected, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(instance))
            return false;

        try
        {
            using var client = CreateClient(apiKey);
            var url = $"{baseUrl}/instance/connectionState/{Uri.EscapeDataString(instance)}";
            using var response = await client.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
                return false;
            var body = await response.Content.ReadAsStringAsync(ct);
            return body.Contains("open", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static bool CheckMonitorProcessRunning(IConfiguration cfg)
    {
        var exePath = cfg["ComunicadosEspeciaisSequence:WhatsAppMonitorExePath"]
            ?? @"C:\SendDocDeploy\WhatsAppEnvioMonitor\WhatsAppEnvioMonitor.exe";

        var processName = Path.GetFileNameWithoutExtension(exePath);
        if (string.IsNullOrWhiteSpace(processName))
            return false;

        return Process.GetProcessesByName(processName).Length > 0;
    }

    private static HttpClient CreateClient(string? apiKey)
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        if (!string.IsNullOrWhiteSpace(apiKey))
            client.DefaultRequestHeaders.TryAddWithoutValidation("apikey", apiKey);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }
}
