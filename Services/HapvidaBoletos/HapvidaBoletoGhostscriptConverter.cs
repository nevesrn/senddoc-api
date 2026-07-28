using System.Diagnostics;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Options;

namespace SendDoc.Api.Services.HapvidaBoletos;

/// <summary>PS template + variaveis (monta) → PDF sem senha via Ghostscript (mesmo padrao dos certificados).</summary>
public sealed class HapvidaBoletoGhostscriptConverter
{
    private readonly string _webRoot;
    private readonly string? _gsPath;

    public HapvidaBoletoGhostscriptConverter(IWebHostEnvironment env, IConfiguration cfg)
    {
        _webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
        _gsPath = cfg.GetSection("Certificado:GhostscriptPath").Value;
    }

    public async Task<string> ConvertAsync(string templatePsPath, string montaPath, string outputPdfPath, CancellationToken ct)
    {
        var tempPs = Path.Combine(
            Path.GetDirectoryName(outputPdfPath)!,
            "temp_" + Path.GetFileNameWithoutExtension(montaPath) + "_" + Guid.NewGuid().ToString("N") + ".ps");

        await using (var sw = new StreamWriter(tempPs, false, Encoding.ASCII))
        {
            sw.Write(await File.ReadAllTextAsync(templatePsPath, Encoding.ASCII, ct));
            sw.Write(await File.ReadAllTextAsync(montaPath, Encoding.Default, ct));
        }

        var gsExe = ResolveGhostscriptPath();
        if (string.IsNullOrWhiteSpace(gsExe) || !File.Exists(gsExe))
            throw new InvalidOperationException("Ghostscript nao encontrado no App Service (tools/gs/gswin64c.exe).");

        var args =
            $"-dBATCH -dNOPAUSE -q -sDEVICE=pdfwrite -dCompatibilityLevel=1.4 -sOutputFile=\"{outputPdfPath}\" \"{tempPs}\"";

        var psi = new ProcessStartInfo
        {
            FileName = gsExe,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Falha ao iniciar Ghostscript.");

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

        return outputPdfPath;
    }

    private string? ResolveGhostscriptPath()
    {
        if (!string.IsNullOrWhiteSpace(_gsPath))
        {
            var expanded = Environment.ExpandEnvironmentVariables(_gsPath);
            if (File.Exists(expanded)) return expanded;
        }

        var local = Path.Combine(_webRoot, "tools", "gs", "gswin64c.exe");
        return File.Exists(local) ? local : null;
    }
}
