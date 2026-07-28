using System.Text;

namespace SendDoc.Api.Services.HapvidaBoletos;

/// <summary>
/// Cadeia fixa: .TXT → _entrada.txt → _processado.txt → PDF.
/// A etapa JsonEnvio (monta) le SOMENTE o arquivo _entrada.txt.
/// </summary>
public static class HapvidaBoletoPipeline
{
    public static string EntradaFileName(string baseName) => baseName + "_entrada.txt";

    public static string ProcessadoFileName(string baseName) => baseName + "_processado.txt";

    public static string BaseNameFromOriginal(string filePath)
        => Path.GetFileNameWithoutExtension(filePath);

    public static string OriginalTxtName(string baseName) => baseName + ".TXT";

    public static async Task RunEntradaAsync(
        IHapvidaBoletoEntradaPreprocessor preprocessor,
        string rawTxtPath,
        string entradaTxtPath,
        string nomeArquivoOriginal,
        string? empresaOverride,
        CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(entradaTxtPath)!);
        await preprocessor.PreprocessAsync(
            rawTxtPath,
            entradaTxtPath,
            nomeArquivoOriginal,
            empresaOverride,
            forcePreprocess: true,
            ct);
    }

    /// <summary>Monta a partir exclusivamente de {nome}_entrada.txt (pos EntradaHapvida).</summary>
    public static async Task RunMontaFromEntradaAsync(
        IHapvidaBoletoMontaBuilder montaBuilder,
        string entradaTxtPath,
        string processadoTxtPath,
        string nomeArquivoOriginal,
        CancellationToken ct)
    {
        if (!File.Exists(entradaTxtPath))
            throw new FileNotFoundException("Arquivo de entrada (_entrada.txt) nao encontrado.", entradaTxtPath);

        var workDir = Path.Combine(Path.GetTempPath(), "hapvida-monta", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);

        try
        {
            var paddedPath = Path.Combine(workDir, nomeArquivoOriginal);
            PadLines(entradaTxtPath, paddedPath, minWidth: 300);

            Directory.CreateDirectory(Path.GetDirectoryName(processadoTxtPath)!);
            await montaBuilder.BuildMontaFileAsync(
                paddedPath,
                processadoTxtPath,
                nomeArquivoOriginal,
                ct);
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { /* ignore */ }
        }
    }

    public static void PadLines(string source, string dest, int minWidth)
    {
        var enc = Encoding.GetEncoding(1252);
        using var reader = new StreamReader(source, enc);
        using var writer = new StreamWriter(dest, false, enc);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (line.Length < minWidth)
                line = line.PadRight(minWidth);
            writer.WriteLine(line);
        }
    }
}
