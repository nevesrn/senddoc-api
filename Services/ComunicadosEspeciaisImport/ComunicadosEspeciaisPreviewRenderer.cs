using Microsoft.AspNetCore.Hosting;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

public sealed class ComunicadosEspeciaisPreviewRenderer
{
    private readonly ComunicadosEspeciaisNdiSpOptions _ndi;
    private readonly IComunicadosEspeciaisTemplateService _templateService;
    private readonly string _webRoot;

    public ComunicadosEspeciaisPreviewRenderer(
        IConfiguration configuration,
        IComunicadosEspeciaisTemplateService templateService,
        IWebHostEnvironment env)
    {
        _ndi = ComunicadosEspeciaisNdiSpOptions.From(configuration.GetSection("NdiSp"));
        _templateService = templateService;
        _webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
    }

    public async Task<string> RenderPreviewHtmlAsync(string tipo, SheetRow row, CancellationToken ct)
    {
        var normalizedTarget = ComunicadosEspeciaisImportValidator.NormalizeImportTarget(tipo)
            ?? throw new InvalidOperationException("Layout invalido para preview: " + tipo);

        var active = await _templateService.GetActiveAsync(normalizedTarget, ct)
            ?? throw new InvalidOperationException("Layout sem template ativo: " + normalizedTarget);

        return RenderPreviewHtmlAsync(active, row, allRows: null, rowIndex: null);
    }

    public string RenderPreviewHtmlAsync(
        ComunicadoEspecialActiveTemplateDto active,
        SheetRow row,
        IReadOnlyList<SheetRow>? allRows = null,
        int? rowIndex = null)
    {
        var options = new ComunicadosEspeciaisVariableResolveOptions { PreviewMode = true };

        if (active.Tipo.Equals("INADIMPLENCIA", StringComparison.OrdinalIgnoreCase))
        {
            var group = allRows is not null && rowIndex.HasValue
                ? ComunicadosEspeciaisInadimplenciaGrouping.FindGroupForRowIndex(allRows, rowIndex.Value)
                : null;

            var tabela = group is { Count: > 0 }
                ? ComunicadosEspeciaisInadimplenciaGrouping.BuildTabelaHtml(group)
                : ComunicadosEspeciaisInadimplenciaGrouping.BuildTabelaHtml(new[]
                {
                    ComunicadosEspeciaisInadimplenciaGrouping.Extract(row)
                });

            options = new ComunicadosEspeciaisVariableResolveOptions
            {
                PreviewMode = true,
                TabelaHtmlOverride = tabela
            };
        }

        var values = ComunicadosEspeciaisVariableResolver.Resolve(active.Variables, row, _ndi, options);
        return ComunicadosEspeciaisTemplateHtml.Render(active.HtmlBody, values);
    }

    public async Task<string> PrepareForPdfAsync(string html, CancellationToken ct) =>
        await ComunicadosEspeciaisHtmlImageInliner.PrepareHtmlForPdfAsync(html, _webRoot, ct);

    internal static string SanitizeCssForPdf(string html) =>
        ComunicadosEspeciaisHtmlImageInliner.SanitizeCssForPdf(html);
}
