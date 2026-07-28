using Microsoft.Extensions.Options;

namespace SendDoc.Api.Services.HapvidaBoletos;

public interface IHapvidaResourceMessageProvider
{
    string? LookupReplacement(string hapvidaMessage);
}

/// <summary>Provider local para CLI/tests. A API usa <see cref="HapvidaBoletosResourceService"/>.</summary>
public sealed class HapvidaResourceMessageProvider : IHapvidaResourceMessageProvider
{
    private readonly Dictionary<string, string> _map;

    public HapvidaResourceMessageProvider(
        IOptions<HapvidaBoletosOptions> options,
        ILogger<HapvidaResourceMessageProvider> log)
    {
        var path = options.Value.ResourceFilePath;
        _map = HapvidaResourceParser.ParseFile(path ?? "");

        if (_map.Count == 0)
            log.LogWarning("hapvida_resource.txt nao encontrado ou vazio em {Path}. Troca de mensagens linha 3 desabilitada.", path);
        else
            log.LogInformation("Carregadas {Count} mensagens de hapvida_resource.txt (local).", _map.Count);
    }

    public string? LookupReplacement(string hapvidaMessage)
    {
        if (string.IsNullOrEmpty(hapvidaMessage)) return null;
        return _map.TryGetValue(hapvidaMessage, out var replacement) ? replacement : null;
    }
}
