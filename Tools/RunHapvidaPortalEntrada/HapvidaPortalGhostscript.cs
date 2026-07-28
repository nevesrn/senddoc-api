using System.Diagnostics;
using System.Text;

namespace RunHapvidaPortalEntrada;

internal static class HapvidaPortalGhostscript
{
    public static async Task ConvertAsync(string templatePsPath, string montaPath, string outputPdfPath, string? gsPathOverride, CancellationToken ct)
    {
        var tempPs = Path.Combine(
            Path.GetDirectoryName(outputPdfPath)!,
            "temp_" + Path.GetFileNameWithoutExtension(montaPath) + "_" + Guid.NewGuid().ToString("N") + ".ps");

        await using (var sw = new StreamWriter(tempPs, false, Encoding.ASCII))
        {
            sw.Write(await File.ReadAllTextAsync(templatePsPath, Encoding.ASCII, ct));
            sw.Write(await File.ReadAllTextAsync(montaPath, Encoding.GetEncoding(1252), ct));
        }

        var gsExe = ResolveGhostscriptPath(gsPathOverride);
        if (string.IsNullOrWhiteSpace(gsExe) || !File.Exists(gsExe))
            throw new InvalidOperationException("Ghostscript nao encontrado (gswin64c.exe).");

        var args =
            $"-dBATCH -dNOPAUSE -q -sDEVICE=pdfwrite -dCompatibilityLevel=1.4 -sOutputFile=\"{outputPdfPath}\" \"{tempPs}\"";

        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = gsExe,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Falha ao iniciar Ghostscript.");

        var stdout = await process.StandardOutput.ReadToEndAsync(ct);
        var stderr = await process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);

        try { File.Delete(tempPs); } catch { /* ignore */ }

        if (process.ExitCode != 0 || !File.Exists(outputPdfPath))
        {
            var detail = (stderr + "\n" + stdout).Trim();
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(detail)
                    ? $"Ghostscript retornou codigo {process.ExitCode}."
                    : detail);
        }
    }

    private static string? ResolveGhostscriptPath(string? overridePath)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
            return overridePath;

        var candidates = new[]
        {
            @"C:\ENTRADA\PROGRAMAS\SendDoc\1 - WEB\1.1 API\SendDoc.Api\wwwroot\tools\gs\gswin64c.exe",
            Path.Combine(AppContext.BaseDirectory, "tools", "gs", "gswin64c.exe"),
            @"C:\Program Files\gs\gs10.04.0\bin\gswin64c.exe",
            @"C:\Program Files\gs\gs10.03.1\bin\gswin64c.exe"
        };

        return candidates.FirstOrDefault(File.Exists);
    }
}
