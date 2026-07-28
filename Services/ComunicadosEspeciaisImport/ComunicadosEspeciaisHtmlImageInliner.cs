using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

internal static class ComunicadosEspeciaisHtmlImageInliner
{
        private static readonly HttpClient Http = CreateHttpClient();

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SendDoc-ComunicadosPdf/1.0");
            return client;
        }

    private static readonly ConcurrentDictionary<string, string> DataUriCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex ImgSrcRegex = new(
        @"\bsrc\s*=\s*(?:""([^""]+)""|'([^']+)')",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string EnsureHttpsImageUrls(string html) =>
        html.Replace(
            "http://cdn.mcauto-images-production.sendgrid.net/",
            "https://cdn.mcauto-images-production.sendgrid.net/",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>Converte imagens em /templates/images/ para data URI (preview local e PDF).</summary>
    public static string EmbedLocalTemplateImages(string html, string webRootPath)
    {
        if (string.IsNullOrWhiteSpace(html))
            return html;

        var imagesDir = Path.Combine(webRootPath, "templates", "images");
        if (!Directory.Exists(imagesDir))
            return html;

        foreach (Match match in ImgSrcRegex.Matches(html))
        {
            var url = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            if (string.IsNullOrWhiteSpace(url) || url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                continue;

            var fileName = TryExtractTemplateImageFileName(url);
            if (fileName is null)
                continue;

            var fullPath = Path.Combine(imagesDir, fileName);
            if (!File.Exists(fullPath))
                continue;

            try
            {
                var bytes = File.ReadAllBytes(fullPath);
                if (bytes.Length == 0)
                    continue;

                var mime = GuessMimeFromUrl(fileName) ?? "image/png";
                var dataUri = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
                html = html.Replace($"\"{url}\"", $"\"{dataUri}\"", StringComparison.Ordinal);
                html = html.Replace($"'{url}'", $"'{dataUri}'", StringComparison.Ordinal);
            }
            catch
            {
                /* ignore */
            }
        }

        return html;
    }

    /// <summary>Converte /templates/images/ para URL absoluta publica (e-mail SendGrid).</summary>
    public static string EnsureAbsoluteTemplateImageUrls(string html, string publicBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(html) || string.IsNullOrWhiteSpace(publicBaseUrl))
            return html;

        var baseUrl = publicBaseUrl.TrimEnd('/');

        foreach (Match match in ImgSrcRegex.Matches(html))
        {
            var url = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            if (string.IsNullOrWhiteSpace(url) || url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                continue;

            var fileName = TryExtractTemplateImageFileName(url);
            if (fileName is null)
                continue;

            var absolute = ComunicadosEspeciaisTemplateUrls.TemplateImageUrl(baseUrl, fileName);
            if (string.Equals(url, absolute, StringComparison.OrdinalIgnoreCase))
                continue;

            html = html.Replace($"\"{url}\"", $"\"{absolute}\"", StringComparison.Ordinal);
            html = html.Replace($"'{url}'", $"'{absolute}'", StringComparison.Ordinal);
        }

        return html;
    }

    public static string PrepareHtmlForEmail(string html, string publicBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(html))
            return html;

        html = EnsureHttpsImageUrls(html);
        html = EnsureAbsoluteTemplateImageUrls(html, publicBaseUrl);
        html = ComunicadosEspeciaisTemplateHtml.ApplyLayoutConstraints(html);
        html = ComunicadosEspeciaisTemplateHtml.EnsureInadimplenciaTableStyles(html);
        return html;
    }

    public static async Task<string> PrepareHtmlForPreviewAsync(string html, string webRootPath, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(html))
            return html;

        html = EnsureHttpsImageUrls(html);
        html = EmbedLocalTemplateImages(html, webRootPath);
        html = await EmbedRemoteImagesAsync(html, ct);
        html = ComunicadosEspeciaisTemplateHtml.EnsureInadimplenciaTableStyles(html);
        html = ComunicadosEspeciaisTemplateHtml.WrapForPreviewDocument(html);
        return html;
    }

    /// <summary>Mesma preparacao do preview/PDF do portal (imagens inline + CSS seguro).</summary>
    public static Task<string> PrepareHtmlForPdfAsync(string html, string webRootPath, CancellationToken ct) =>
        PrepareHtmlForPdfAsync(html, webRootPath, configuration: null, ct);

    public static async Task<string> PrepareHtmlForPdfAsync(
        string html,
        string webRootPath,
        IConfiguration? configuration,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(html))
            return html;

        html = EnsureHttpsImageUrls(html);

        if (configuration is not null)
        {
            var publicBase = ComunicadosEspeciaisTemplateUrls.ResolvePublicBaseUrl(configuration);
            html = EnsureAbsoluteTemplateImageUrls(html, publicBase);
        }

        html = EmbedLocalTemplateImages(html, webRootPath);
        // Dink/wkhtml carregam imagens remotas (LoadImages=true). Evita base64 gigante no Azure.
        html = ComunicadosEspeciaisTemplateHtml.EnsureInadimplenciaTableStyles(html);
        return SanitizeCssForPdf(html);
    }

    internal static string SanitizeCssForPdf(string html)
    {
        html = Regex.Replace(html, @"-webkit-text-stroke-width:\s*[^;""'}]+;?", "", RegexOptions.IgnoreCase);
        html = Regex.Replace(html, @"white-space-collapse:\s*[^;""'}]+;?", "", RegexOptions.IgnoreCase);
        html = Regex.Replace(html, @"text-wrap-mode:\s*[^;""'}]+;?", "", RegexOptions.IgnoreCase);
        html = Regex.Replace(html, @"text-decoration-thickness:\s*[^;""'}]+;?", "", RegexOptions.IgnoreCase);
        html = Regex.Replace(html, @"text-decoration-style:\s*[^;""'}]+;?", "", RegexOptions.IgnoreCase);
        html = Regex.Replace(html, @"text-decoration-color:\s*[^;""'}]+;?", "", RegexOptions.IgnoreCase);
        html = Regex.Replace(html, @"\bdisplay\s*:\s*none\b[^;""'}]*;?", "", RegexOptions.IgnoreCase);
        html = Regex.Replace(html, @"\bvisibility\s*:\s*hidden\b[^;""'}]*;?", "", RegexOptions.IgnoreCase);
        html = Regex.Replace(html, @"\bopacity\s*:\s*0(\.0+)?\b[^;""'}]*;?", "", RegexOptions.IgnoreCase);
        html = Regex.Replace(html, @"\bmso-hide\s*:\s*all\b[^;""'}]*;?", "", RegexOptions.IgnoreCase);
        return html;
    }

    public static async Task<string> EmbedRemoteImagesAsync(string html, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(html))
            return html;

        var urls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in ImgSrcRegex.Matches(html))
        {
            var url = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            if (!string.IsNullOrWhiteSpace(url) && !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                urls.Add(url);
        }

        var dataUris = await DownloadDataUrisAsync(urls, ct);
        foreach (var (url, dataUri) in dataUris)
        {
            html = html.Replace($"\"{url}\"", $"\"{dataUri}\"", StringComparison.Ordinal);
            html = html.Replace($"'{url}'", $"'{dataUri}'", StringComparison.Ordinal);
        }

        return html;
    }

    private static async Task<Dictionary<string, string>> DownloadDataUrisAsync(IEnumerable<string> urls, CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pending = urls
            .Where(u => !string.IsNullOrWhiteSpace(u) && !u.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(async url =>
            {
                var dataUri = await GetDataUriAsync(url, ct);
                return (url, dataUri);
            })
            .ToArray();

        foreach (var item in await Task.WhenAll(pending))
        {
            if (!string.IsNullOrWhiteSpace(item.dataUri))
                result[item.url] = item.dataUri;
        }

        return result;
    }

    private static string? TryExtractTemplateImageFileName(string url)
    {
        var path = url;
        if (Uri.TryCreate(url, UriKind.Absolute, out var absolute))
            path = absolute.AbsolutePath;

        var marker = "/templates/images/";
        var idx = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return null;

        var fileName = path[(idx + marker.Length)..].TrimStart('/');
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Contains("..", StringComparison.Ordinal))
            return null;

        return Path.GetFileName(fileName);
    }

    private static async Task<string?> GetDataUriAsync(string url, CancellationToken ct)
    {
        var normalized = NormalizeUrl(url);
        if (DataUriCache.TryGetValue(normalized, out var cached))
            return cached;

        try
        {
            using var response = await Http.GetAsync(normalized, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                return null;

            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length == 0)
                return null;

            var mime = response.Content.Headers.ContentType?.MediaType
                ?? GuessMimeFromUrl(normalized)
                ?? "image/png";
            var dataUri = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
            DataUriCache.TryAdd(normalized, dataUri);
            return dataUri;
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeUrl(string url)
    {
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return "https://" + url[7..];
        return url;
    }

    private static string? GuessMimeFromUrl(string url)
    {
        var ext = Path.GetExtension(url.Split('?', '#')[0]).ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            _ => null
        };
    }
}
