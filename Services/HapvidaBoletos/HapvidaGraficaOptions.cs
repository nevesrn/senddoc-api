namespace SendDoc.Api.Services.HapvidaBoletos;

public sealed class HapvidaGraficaOptions
{
    public const string SectionName = "HapvidaGrafica";

    /// <summary>Base da API Hapvida (homologacao ou producao).</summary>
    public string BaseUrl { get; set; } = "https://api-hml.hapvida.com.br";

    public string TokenPath { get; set; } = "/identity/api/v1/token";

    public string SubscriptionKey { get; set; } = "";

    public string ClientId { get; set; } = "";

    public string ClientSecret { get; set; } = "";

    public string Scope { get; set; } = "";

    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>Limite da API Hapvida por arquivo (5 MB).</summary>
    public long MaxPdfUploadBytes { get; set; } = 5_242_880;

    /// <summary>Consulta periodica GET /status das remessas ainda nao aprovadas com PDF Pendente.</summary>
    public bool StatusPollEnabled { get; set; } = true;

    public int StatusPollMinutes { get; set; } = 10;

    public int StatusPollMaxPerRound { get; set; } = 40;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(BaseUrl)
        && !string.IsNullOrWhiteSpace(SubscriptionKey)
        && !string.IsNullOrWhiteSpace(ClientId)
        && !string.IsNullOrWhiteSpace(ClientSecret)
        && !string.IsNullOrWhiteSpace(Scope);
}
