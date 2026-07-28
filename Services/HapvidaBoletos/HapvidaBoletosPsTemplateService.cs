using Microsoft.Extensions.Options;
using SendDoc.Api.Services;

namespace SendDoc.Api.Services.HapvidaBoletos;

public sealed record HapvidaPsTemplateDto(string FileName, string? DisplayName, string BlobPath, long SizeBytes, DateTime? UpdatedAt);

public interface IHapvidaBoletosPsTemplateService
{
    Task<HapvidaPsTemplateDto> UploadAsync(IFormFile file, CancellationToken ct);
    Task<IReadOnlyList<HapvidaPsTemplateDto>> ListAsync(CancellationToken ct);
    Task<Stream?> OpenReadAsync(string fileName, CancellationToken ct);
}

public sealed class HapvidaBoletosPsTemplateService : IHapvidaBoletosPsTemplateService
{
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase) { ".ps" };

    private static readonly Dictionary<string, string> DisplayNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["HAPVIDA_BOL_ESP_EMAIL_HAPVIDA_FINAL.ps"] = "HAPVIDA",
        ["HAPVIDA_BOL_ESP_EMAIL_NDISP_FINAL.ps"] = "NDISP",
        ["HAPVIDA_BOL_ESP_EMAIL_CCG_FINAL.ps"] = "CCG",
        ["HAPVIDA_BOL_ESP_EMAIL_CLINIPAM_FINAL.ps"] = "CLINIPAM",
        ["HAPVIDA_BOL_ESP_EMAIL_NDIMG_FINAL.ps"] = "NDIMG",
    };

    private readonly AzureBlobService _blob;
    private readonly HapvidaBoletosOptions _opt;

    public HapvidaBoletosPsTemplateService(AzureBlobService blob, IOptions<HapvidaBoletosOptions> options)
    {
        _blob = blob;
        _opt = options.Value;
    }

    public async Task<HapvidaPsTemplateDto> UploadAsync(IFormFile file, CancellationToken ct)
    {
        if (file.Length == 0)
            throw new InvalidOperationException("Arquivo vazio.");

        if (file.Length > 10 * 1024 * 1024)
            throw new InvalidOperationException("Template excede 10 MB.");

        var safeName = SanitizePsFileName(file.FileName);
        var ext = Path.GetExtension(safeName);
        if (!AllowedExtensions.Contains(ext))
            throw new InvalidOperationException("Envie um arquivo .ps (PostScript).");

        await using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        var blobPath = BuildBlobPath(safeName);
        await _blob.UploadAsync(blobPath, ms.ToArray(), ct);

        return ToDto(safeName, blobPath, file.Length, DateTime.UtcNow);
    }

    public Task<IReadOnlyList<HapvidaPsTemplateDto>> ListAsync(CancellationToken ct)
    {
        var items = KnownTemplateNames()
            .Select(name => ToDto(name, BuildBlobPath(name), 0, null))
            .ToList();
        return Task.FromResult<IReadOnlyList<HapvidaPsTemplateDto>>(items);
    }

    public Task<Stream?> OpenReadAsync(string fileName, CancellationToken ct)
    {
        var safeName = SanitizePsFileName(fileName);
        return _blob.TryDownloadAsync(BuildBlobPath(safeName), ct);
    }

    internal static string? GetDisplayName(string fileName)
        => DisplayNames.TryGetValue(fileName, out var label) ? label : null;

    internal static IReadOnlyList<string> KnownTemplateNames() =>
    [
        "HAPVIDA_BOL_ESP_EMAIL_FINAL.ps",
        "HAPVIDA_BOL_ESP_EMAIL_HAPVIDA_FINAL.ps",
        "HAPVIDA_BOL_ESP_EMAIL_NDISP_FINAL.ps",
        "HAPVIDA_BOL_ESP_EMAIL_CCG_FINAL.ps",
        "HAPVIDA_BOL_ESP_EMAIL_CLINIPAM_FINAL.ps",
        "HAPVIDA_BOL_ESP_EMAIL_NDIMG_FINAL.ps",
        "HAPVIDA_BOL_PJ_EMAIL_NDISP.ps",
        "HAPVIDA_BOL_PJ_EMAIL_NDISP_COOP.ps"
    ];

    private HapvidaPsTemplateDto ToDto(string fileName, string blobPath, long sizeBytes, DateTime? updatedAt)
        => new(fileName, GetDisplayName(fileName), blobPath, sizeBytes, updatedAt);

    private string BuildBlobPath(string fileName) =>
        (_opt.PsBlobPrefix.TrimEnd('/') + "/" + fileName).Replace('\\', '/');

    private static string SanitizePsFileName(string raw)
    {
        var name = Path.GetFileName(raw ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidOperationException("Nome de arquivo invalido.");

        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');

        if (!name.EndsWith(".ps", StringComparison.OrdinalIgnoreCase))
            name += ".ps";

        return name.ToUpperInvariant();
    }
}
