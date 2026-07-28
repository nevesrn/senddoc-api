using Microsoft.Extensions.Options;

namespace SendDoc.Api.Services.HapvidaBoletos;

public sealed class HapvidaBoletosOptions
{
    public const string SectionName = "HapvidaBoletos";

    /// <summary>Prefixo no Azure Blob Storage para templates .ps (ex.: HAPVIDA_BOLETOS/PS/).</summary>
    public string PsBlobPrefix { get; set; } = "HAPVIDA_BOLETOS/PS/";

    /// <summary>Único usuário autorizado a importar templates .ps.</summary>
    public string PsTemplateUploadAllowedEmail { get; set; } = "rogeriorochaneves@gmail.com";

    public int MaxTxtBytes { get; set; } = 50 * 1024 * 1024;

    public int GenerateTimeoutSeconds { get; set; } = 600;

    /// <summary>Blob path de hapvida_resource.txt (troca mensagens linha 3 no App Service).</summary>
    public string ResourceBlobPath { get; set; } = "HAPVIDA_BOLETOS/RESOURCE/hapvida_resource.txt";

    /// <summary>Caminho local de fallback quando o blob nao estiver disponivel.</summary>
    public string ResourceFilePath { get; set; } = @"C:\ENTRADA\RESOURCES\resource\hapvida_resource.txt";

    /// <summary>Se true, aplica HAPVIDA_SEPACAO_BOLETO antes do monta (detecta TXT ja processado).</summary>
    public bool PreprocessEntrada { get; set; } = true;
}
