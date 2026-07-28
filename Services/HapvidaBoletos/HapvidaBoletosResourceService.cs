using Microsoft.Extensions.Options;
using SendDoc.Api.Services;

namespace SendDoc.Api.Services.HapvidaBoletos;

public sealed record HapvidaResourceStatusDto(
    string Source,
    int MessageCount,
    string BlobPath,
    long? SizeBytes,
    DateTime? UpdatedAt,
    string? LocalFallbackPath);

public sealed record HapvidaResourceUploadResultDto(
    string FileName,
    string BlobPath,
    long SizeBytes,
    int MessageCount,
    DateTime UpdatedAt);

public interface IHapvidaBoletosResourceService : IHapvidaResourceMessageProvider
{
    Task<HapvidaResourceStatusDto> GetStatusAsync(CancellationToken ct);
    Task<HapvidaResourceUploadResultDto> UploadAsync(IFormFile file, CancellationToken ct);
    Task ReloadAsync(CancellationToken ct);
}

public sealed class HapvidaBoletosResourceService : IHapvidaBoletosResourceService, IHostedService
{
    public const string DefaultBlobPath = "HAPVIDA_BOLETOS/RESOURCE/hapvida_resource.txt";
    public const string DefaultFileName = "hapvida_resource.txt";

    private readonly AzureBlobService _blob;
    private readonly HapvidaBoletosOptions _opt;
    private readonly ILogger<HapvidaBoletosResourceService> _log;
    private readonly object _sync = new();

    private Dictionary<string, string> _map = new(StringComparer.Ordinal);
    private HapvidaResourceStatusDto _status = new("none", 0, DefaultBlobPath, null, null, null);

    public HapvidaBoletosResourceService(
        AzureBlobService blob,
        IOptions<HapvidaBoletosOptions> options,
        ILogger<HapvidaBoletosResourceService> log)
    {
        _blob = blob;
        _opt = options.Value;
        _log = log;
    }

    public Task StartAsync(CancellationToken cancellationToken)
        => ReloadAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken)
        => Task.CompletedTask;

    public string? LookupReplacement(string hapvidaMessage)
    {
        if (string.IsNullOrEmpty(hapvidaMessage)) return null;

        lock (_sync)
        {
            return _map.TryGetValue(hapvidaMessage, out var replacement) ? replacement : null;
        }
    }

    public Task<HapvidaResourceStatusDto> GetStatusAsync(CancellationToken ct)
    {
        lock (_sync)
        {
            return Task.FromResult(_status);
        }
    }

    public async Task<HapvidaResourceUploadResultDto> UploadAsync(IFormFile file, CancellationToken ct)
    {
        if (file.Length == 0)
            throw new InvalidOperationException("Arquivo vazio.");

        if (file.Length > 2 * 1024 * 1024)
            throw new InvalidOperationException("Resource excede 2 MB.");

        var safeName = SanitizeResourceFileName(file.FileName);
        if (!safeName.Equals(DefaultFileName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Envie o arquivo {DefaultFileName}.");

        await using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();

        var map = HapvidaResourceParser.ParseBytes(bytes);
        if (map.Count == 0)
            throw new InvalidOperationException("Nenhuma linha valida (formato original#substituto).");

        var blobPath = ResolveBlobPath();
        await _blob.UploadAsync(blobPath, bytes, ct);

        var updatedAt = DateTime.UtcNow;
        ApplyLoadedMap(map, "blob", blobPath, bytes.LongLength, updatedAt, _opt.ResourceFilePath);
        _log.LogInformation(
            "hapvida_resource.txt atualizado no blob ({Count} mensagens, {Bytes} bytes).",
            map.Count,
            bytes.Length);

        return new HapvidaResourceUploadResultDto(safeName, blobPath, bytes.LongLength, map.Count, updatedAt);
    }

    public async Task ReloadAsync(CancellationToken ct)
    {
        var blobPath = ResolveBlobPath();
        var localPath = _opt.ResourceFilePath;

        try
        {
            await using var stream = await _blob.TryDownloadAsync(blobPath, ct);
            if (stream is not null)
            {
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms, ct);
                var bytes = ms.ToArray();
                if (bytes.Length > 0)
                {
                    var map = HapvidaResourceParser.ParseBytes(bytes);
                    ApplyLoadedMap(map, "blob", blobPath, bytes.LongLength, DateTime.UtcNow, localPath);
                    _log.LogInformation(
                        "Carregadas {Count} mensagens de hapvida_resource.txt (Azure Blob).",
                        map.Count);
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Falha ao ler hapvida_resource.txt do blob {Path}. Tentando fallback local.", blobPath);
        }

        if (!string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath))
        {
            try
            {
                var map = HapvidaResourceParser.ParseFile(localPath);
                var info = new FileInfo(localPath);
                ApplyLoadedMap(map, "local", blobPath, info.Length, info.LastWriteTimeUtc, localPath);
                _log.LogInformation(
                    "Carregadas {Count} mensagens de hapvida_resource.txt (fallback local: {Path}).",
                    map.Count,
                    localPath);
                return;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Falha ao ler hapvida_resource.txt em {Path}.", localPath);
            }
        }

        ApplyLoadedMap(new Dictionary<string, string>(StringComparer.Ordinal), "none", blobPath, null, null, localPath);
        _log.LogWarning(
            "hapvida_resource.txt indisponivel (blob e local). Troca de mensagens linha 3 desabilitada.");
    }

    private void ApplyLoadedMap(
        Dictionary<string, string> map,
        string source,
        string blobPath,
        long? sizeBytes,
        DateTime? updatedAt,
        string? localFallbackPath)
    {
        lock (_sync)
        {
            _map = map;
            _status = new HapvidaResourceStatusDto(
                source,
                map.Count,
                blobPath,
                sizeBytes,
                updatedAt,
                localFallbackPath);
        }
    }

    private string ResolveBlobPath()
    {
        var path = string.IsNullOrWhiteSpace(_opt.ResourceBlobPath)
            ? DefaultBlobPath
            : _opt.ResourceBlobPath.Trim().Replace('\\', '/');
        return path;
    }

    private static string SanitizeResourceFileName(string raw)
    {
        var name = Path.GetFileName(raw ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidOperationException("Nome de arquivo invalido.");

        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');

        return name.ToLowerInvariant();
    }
}
