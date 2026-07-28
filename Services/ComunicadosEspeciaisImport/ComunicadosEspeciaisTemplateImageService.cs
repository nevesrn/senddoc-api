using Microsoft.AspNetCore.Hosting;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

public sealed record TemplateImageDto(
    string FileName,
    string Url,
    string RelativePath,
    string PreviewUrl,
    long SizeBytes,
    DateTime ModifiedAt);

public interface IComunicadosEspeciaisTemplateImageService
{
    string ImagesDirectory { get; }
    Task<TemplateImageDto> UploadAsync(IFormFile file, string publicBaseUrl, string previewBaseUrl, CancellationToken ct);
    Task<IReadOnlyList<TemplateImageDto>> ListAsync(string publicBaseUrl, string previewBaseUrl, CancellationToken ct);
    Task<bool> DeleteAsync(string fileName, CancellationToken ct);
}

public sealed class ComunicadosEspeciaisTemplateImageService : IComunicadosEspeciaisTemplateImageService
{
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp"
    };

    private static readonly HashSet<string> AllowedContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/jpeg", "image/gif", "image/webp"
    };

    private readonly string _imagesDir;
    private readonly int _maxBytes;

    public ComunicadosEspeciaisTemplateImageService(IConfiguration configuration, IWebHostEnvironment env)
    {
        var webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
        _imagesDir = Path.Combine(webRoot, "templates", "images");
        _maxBytes = Math.Max(256 * 1024, configuration.GetValue("ComunicadosEspeciaisTemplates:MaxImageBytes", 2 * 1024 * 1024));
        Directory.CreateDirectory(_imagesDir);
    }

    public string ImagesDirectory => _imagesDir;

    public async Task<TemplateImageDto> UploadAsync(IFormFile file, string publicBaseUrl, string previewBaseUrl, CancellationToken ct)
    {
        if (file.Length == 0)
            throw new InvalidOperationException("Arquivo vazio.");

        if (file.Length > _maxBytes)
            throw new InvalidOperationException($"Imagem excede o tamanho maximo de {_maxBytes / 1024 / 1024} MB.");

        var ext = Path.GetExtension(file.FileName);
        if (string.IsNullOrWhiteSpace(ext) || !AllowedExtensions.Contains(ext))
            throw new InvalidOperationException("Formato invalido. Use PNG, JPG, GIF ou WEBP.");

        if (!string.IsNullOrWhiteSpace(file.ContentType) && !AllowedContentTypes.Contains(file.ContentType))
            throw new InvalidOperationException("Tipo de conteudo invalido para imagem.");

        var safeExt = ext.ToLowerInvariant();
        var fileName = $"{Guid.NewGuid():N}{safeExt}";
        var fullPath = Path.Combine(_imagesDir, fileName);

        await using (var stream = File.Create(fullPath))
        {
            await file.CopyToAsync(stream, ct);
        }

        var info = new FileInfo(fullPath);
        return ToDto(info, publicBaseUrl, previewBaseUrl);
    }

    public Task<IReadOnlyList<TemplateImageDto>> ListAsync(string publicBaseUrl, string previewBaseUrl, CancellationToken ct)
    {
        if (!Directory.Exists(_imagesDir))
            return Task.FromResult<IReadOnlyList<TemplateImageDto>>(Array.Empty<TemplateImageDto>());

        var items = Directory.EnumerateFiles(_imagesDir)
            .Where(path => AllowedExtensions.Contains(Path.GetExtension(path)))
            .Select(path => new FileInfo(path))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => ToDto(f, publicBaseUrl, previewBaseUrl))
            .ToList();

        return Task.FromResult<IReadOnlyList<TemplateImageDto>>(items);
    }

    public Task<bool> DeleteAsync(string fileName, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var safeName = SanitizeFileName(fileName);
        if (safeName is null)
            return Task.FromResult(false);

        var fullPath = Path.Combine(_imagesDir, safeName);
        if (!File.Exists(fullPath))
            return Task.FromResult(false);

        File.Delete(fullPath);
        return Task.FromResult(true);
    }

    private static string? SanitizeFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return null;

        var name = Path.GetFileName(fileName.Trim());
        if (string.IsNullOrWhiteSpace(name) || !AllowedExtensions.Contains(Path.GetExtension(name)))
            return null;

        return name;
    }

    private static TemplateImageDto ToDto(FileInfo info, string publicBaseUrl, string previewBaseUrl)
    {
        var relativePath = $"/templates/images/{info.Name}";
        var publicUrl = $"{publicBaseUrl.TrimEnd('/')}{relativePath}";
        var previewUrl = $"{previewBaseUrl.TrimEnd('/')}{relativePath}";
        return new TemplateImageDto(
            info.Name,
            publicUrl,
            relativePath,
            previewUrl,
            info.Length,
            info.LastWriteTimeUtc);
    }
}
