using Microsoft.Extensions.Options;

namespace SendDoc.Api.Services.HapvidaBoletos;

public sealed record HapvidaPdfGenerateResult(
    byte[] PdfBytes,
    string OutputFileName,
    int PageCountHint,
    string? Log);

public interface IHapvidaBoletosPdfService
{
    Task<HapvidaPdfGenerateResult> GenerateAsync(
        IFormFile txtFile,
        string templateFileName,
        string? empresa,
        bool? preprocessOverride,
        CancellationToken ct);
}

public sealed class HapvidaBoletosPdfService : IHapvidaBoletosPdfService
{
    private readonly IHapvidaBoletosPsTemplateService _templates;
    private readonly IHapvidaBoletoEntradaPreprocessor _preprocessor;
    private readonly IHapvidaBoletoMontaBuilder _montaBuilder;
    private readonly HapvidaBoletoGhostscriptConverter _gs;
    private readonly HapvidaBoletosOptions _opt;

    public HapvidaBoletosPdfService(
        IHapvidaBoletosPsTemplateService templates,
        IHapvidaBoletoEntradaPreprocessor preprocessor,
        IHapvidaBoletoMontaBuilder montaBuilder,
        HapvidaBoletoGhostscriptConverter gs,
        IOptions<HapvidaBoletosOptions> options)
    {
        _templates = templates;
        _preprocessor = preprocessor;
        _montaBuilder = montaBuilder;
        _gs = gs;
        _opt = options.Value;
    }

    public async Task<HapvidaPdfGenerateResult> GenerateAsync(
        IFormFile txtFile,
        string templateFileName,
        string? empresa,
        bool? preprocessOverride,
        CancellationToken ct)
    {
        if (txtFile.Length == 0)
            throw new InvalidOperationException("Arquivo TXT vazio.");

        if (txtFile.Length > _opt.MaxTxtBytes)
            throw new InvalidOperationException($"TXT excede {_opt.MaxTxtBytes / 1024 / 1024} MB.");

        var safeTxtName = SanitizeTxtFileName(txtFile.FileName);
        var workRoot = Path.Combine(Path.GetTempPath(), "hapvida-boletos", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workRoot);

        try
        {
            var txtPath = Path.Combine(workRoot, safeTxtName);
            await using (var fs = File.Create(txtPath))
                await txtFile.CopyToAsync(fs, ct);

            var psLocal = Path.Combine(workRoot, Path.GetFileName(templateFileName));
            await using (var psStream = await _templates.OpenReadAsync(templateFileName, ct))
            {
                if (psStream is null)
                    throw new InvalidOperationException($"Template nao encontrado no Azure Blob: {templateFileName}");

                await using (var psOut = File.Create(psLocal))
                    await psStream.CopyToAsync(psOut, ct);
            }

            var baseName = Path.GetFileNameWithoutExtension(safeTxtName);
            var entradaPath = Path.Combine(workRoot, HapvidaBoletoPipeline.EntradaFileName(baseName));
            var processadoPath = Path.Combine(workRoot, HapvidaBoletoPipeline.ProcessadoFileName(baseName));

            var shouldPreprocess = preprocessOverride != false && (preprocessOverride == true || _opt.PreprocessEntrada);
            if (shouldPreprocess)
            {
                // 1) .TXT → _entrada.txt
                await HapvidaBoletoPipeline.RunEntradaAsync(
                    _preprocessor, txtPath, entradaPath, safeTxtName, empresa, ct);
            }
            else
            {
                entradaPath = txtPath;
            }

            // 2) _entrada.txt → _processado.txt (monta)
            await HapvidaBoletoPipeline.RunMontaFromEntradaAsync(
                _montaBuilder, entradaPath, processadoPath, safeTxtName, ct);

            // 3) _processado.txt + .ps → PDF
            var pdfPath = Path.Combine(workRoot, baseName + ".pdf");
            await _gs.ConvertAsync(psLocal, processadoPath, pdfPath, ct);

            var pdfBytes = await File.ReadAllBytesAsync(pdfPath, ct);
            return new HapvidaPdfGenerateResult(pdfBytes, Path.GetFileName(pdfPath), 0, null);
        }
        finally
        {
            try { Directory.Delete(workRoot, recursive: true); } catch { /* ignore */ }
        }
    }

    private static string SanitizeTxtFileName(string raw)
    {
        var name = Path.GetFileName(raw ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name))
            name = "BOLETO.TXT";

        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');

        return name.ToUpperInvariant();
    }
}
