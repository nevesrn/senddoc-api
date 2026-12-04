using System.Diagnostics;
using System.Text.Json;

namespace SendDoc.Api.Services;

public sealed class BoletoFuroWorkerStatus(IConfiguration cfg)
{
    public const string ServiceName = "SendDocBoletoFuroWatch";

    public BoletoFuroWorkerSnapshot Read()
    {
        var heartbeatPath = cfg["BoletoFuro:HeartbeatPath"]
            ?? @"C:\SendDocDeploy\BoletoFuroWatch\heartbeat.json";
        var pollMinutes = int.TryParse(cfg["BoletoFuro:PollMinutes"], out var p) ? p : 60;

        DateTimeOffset? lastUtc = null;
        int? lastAbertos = null;
        string? lastAlvo = null;
        string? heartbeatError = null;

        if (File.Exists(heartbeatPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(heartbeatPath));
                var root = doc.RootElement;
                if (root.TryGetProperty("utc", out var utc) && DateTimeOffset.TryParse(utc.GetString(), out var parsed))
                    lastUtc = parsed;
                if (root.TryGetProperty("abertos", out var ab) && ab.TryGetInt32(out var n))
                    lastAbertos = n;
                lastAlvo = root.TryGetProperty("alvoVencimento", out var av) ? av.GetString() : null;
            }
            catch (Exception ex)
            {
                heartbeatError = ex.GetType().Name;
            }
        }

        var ageMin = lastUtc.HasValue
            ? (DateTimeOffset.UtcNow - lastUtc.Value).TotalMinutes
            : (double?)null;
        var heartbeatOk = ageMin.HasValue && ageMin.Value <= Math.Max(pollMinutes * 2.5, 15);
        var windowsStatus = TryQueryWindowsService(ServiceName);
        var rodando = heartbeatOk
            || string.Equals(windowsStatus, "RUNNING", StringComparison.OrdinalIgnoreCase);

        return new BoletoFuroWorkerSnapshot(
            rodando,
            windowsStatus,
            heartbeatOk,
            lastUtc,
            lastAbertos,
            lastAlvo,
            heartbeatPath,
            heartbeatError,
            pollMinutes);
    }

    static string? TryQueryWindowsService(string name)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = "query " + name,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            foreach (var line in output.Split('\n'))
            {
                if (line.Contains("STATE", StringComparison.OrdinalIgnoreCase)
                    && line.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
                    return "RUNNING";
                if (line.Contains("STATE", StringComparison.OrdinalIgnoreCase)
                    && line.Contains("STOPPED", StringComparison.OrdinalIgnoreCase))
                    return "STOPPED";
            }

            if (output.Contains("1060") || output.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
                return "NOT_INSTALLED";
        }
        catch
        {
            return null;
        }

        return null;
    }
}

public sealed record BoletoFuroWorkerSnapshot(
    bool Rodando,
    string? WindowsServiceStatus,
    bool HeartbeatOk,
    DateTimeOffset? LastUtc,
    int? LastAbertos,
    string? LastAlvoVencimento,
    string HeartbeatPath,
    string? HeartbeatError,
    int PollMinutes);
