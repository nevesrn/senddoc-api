using System.Globalization;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

public sealed class ComunicadosEspeciaisBatchRenderer
{
    private readonly ComunicadosEspeciaisNdiSpOptions _ndi;
    private readonly IComunicadosEspeciaisTemplateService _templateService;

    public ComunicadosEspeciaisBatchRenderer(
        IConfiguration configuration,
        IComunicadosEspeciaisTemplateService templateService)
    {
        _ndi = ComunicadosEspeciaisNdiSpOptions.From(configuration.GetSection("NdiSp"));
        _templateService = templateService;
    }

    public async Task<IReadOnlyList<ComunicadosEspeciaisReleaseItem>> BuildReleaseItemsAsync(
        string tipo,
        IReadOnlyList<SheetRow> rows,
        bool emailOnly,
        CancellationToken ct)
    {
        var normalizedTarget = ComunicadosEspeciaisImportValidator.NormalizeImportTarget(tipo)
            ?? throw new InvalidOperationException("Layout invalido para release: " + tipo);

        var active = await _templateService.GetActiveAsync(normalizedTarget, ct)
            ?? throw new InvalidOperationException("Layout sem template ativo: " + normalizedTarget);

        if (!ComunicadosEspeciaisTemplateApelido.IsLegacyImportTipo(normalizedTarget))
            return BuildGenericLayout(active, normalizedTarget, rows, emailOnly);

        return normalizedTarget switch
        {
            "INADIMPLENCIA" => BuildInadimplencia(active, rows, emailOnly),
            "IMOTIVADO" => BuildImotivado(active, rows, emailOnly),
            "COMUNICADO" => BuildComunicado(active, rows, emailOnly),
            _ => throw new InvalidOperationException("Layout invalido para release: " + normalizedTarget)
        };
    }

    private IReadOnlyList<ComunicadosEspeciaisReleaseItem> BuildInadimplencia(
        ComunicadoEspecialActiveTemplateDto template,
        IReadOnlyList<SheetRow> rows,
        bool emailOnly)
    {
        var groups = ComunicadosEspeciaisInadimplenciaGrouping.GroupRows(rows);
        var result = new List<ComunicadosEspeciaisReleaseItem>();

        foreach (var group in groups)
        {
            var first = group.First();
            if (!ComunicadosEspeciaisRowHelpers.HasAnyContact(first.Row, emailOnly))
                continue;

            var contact = ComunicadosEspeciaisRowHelpers.ExtractContactInfo(first.Row, emailOnly);
            var codigo = Guid.NewGuid().ToString("N");
            var tabela = ComunicadosEspeciaisInadimplenciaGrouping.BuildTabelaHtml(group);

            var values = ComunicadosEspeciaisVariableResolver.Resolve(
                template.Variables,
                first.Row,
                _ndi,
                new ComunicadosEspeciaisVariableResolveOptions
                {
                    PreviewMode = false,
                    TabelaHtmlOverride = tabela
                });

            var operadora = ComunicadosEspeciaisRowHelpers.ResolveOperadora(first.Row, _ndi);
            var html = ComunicadosEspeciaisTemplateHtml.Render(template.HtmlBody, values);

            result.Add(new ComunicadosEspeciaisReleaseItem(
                codigo,
                "INADIMPLENCIA",
                first.Empresa,
                null,
                null,
                first.Email,
                html,
                _ndi.Prefixo + codigo,
                operadora,
                _ndi.RemetenteNotificacao,
                "COMUNICADO " + operadora,
                contact));
        }

        return result;
    }

    private IReadOnlyList<ComunicadosEspeciaisReleaseItem> BuildImotivado(
        ComunicadoEspecialActiveTemplateDto template,
        IReadOnlyList<SheetRow> rows,
        bool emailOnly)
    {
        var result = new List<ComunicadosEspeciaisReleaseItem>();
        foreach (var row in rows)
        {
            var empresa = ComunicadosEspeciaisRowHelpers.SheetValue(row, 1, "EMPRESA", "RAZAOSOCIAL", "NOMEEMPRESA", "NOMEDAEMPRESA");
            var cpfCnpj = ComunicadosEspeciaisRowHelpers.SheetValue(row, 2, "CPF", "CNPJ", "CPFCNPJ", "CPF/CNPJ");
            var data = ComunicadosEspeciaisRowHelpers.FormatDateText(ComunicadosEspeciaisRowHelpers.SheetValue(row, 3, "DATA", "DATAADESAO", "DATAREF", "DATAREFERENCIA"));
            var email = ComunicadosEspeciaisRowHelpers.FirstEmail(row);
            if (string.IsNullOrWhiteSpace(empresa) || !ComunicadosEspeciaisRowHelpers.HasAnyContact(row, emailOnly))
                continue;

            var contact = ComunicadosEspeciaisRowHelpers.ExtractContactInfo(row, emailOnly);
            var codigo = Guid.NewGuid().ToString("N");
            var values = ComunicadosEspeciaisVariableResolver.Resolve(
                template.Variables,
                row,
                _ndi,
                new ComunicadosEspeciaisVariableResolveOptions { PreviewMode = false });

            var operadora = ComunicadosEspeciaisRowHelpers.ResolveOperadora(row, _ndi);
            var html = ComunicadosEspeciaisTemplateHtml.Render(template.HtmlBody, values);

            result.Add(new ComunicadosEspeciaisReleaseItem(
                codigo,
                "IMOTIVADO",
                empresa,
                cpfCnpj,
                ComunicadosEspeciaisRowHelpers.ParseDate(data),
                email,
                html,
                _ndi.Prefixo + codigo,
                operadora,
                _ndi.RemetenteNotificacao,
                "COMUNICADO " + operadora,
                contact));
        }

        return result;
    }

    private IReadOnlyList<ComunicadosEspeciaisReleaseItem> BuildComunicado(
        ComunicadoEspecialActiveTemplateDto template,
        IReadOnlyList<SheetRow> rows,
        bool emailOnly)
    {
        var result = new List<ComunicadosEspeciaisReleaseItem>();
        foreach (var row in rows)
        {
            var operadora = ComunicadosEspeciaisRowHelpers.ResolveOperadora(row, _ndi);

            var empresa = ComunicadosEspeciaisRowHelpers.SheetValue(row, 1, "EMPRESA", "RAZAOSOCIAL", "NOMEEMPRESA", "NOMEDAEMPRESA");
            var assunto = ComunicadosEspeciaisRowHelpers.SheetValue(row, 2, "ASSUNTO", "TITULO", "COMUNICADO");
            if (string.IsNullOrWhiteSpace(assunto))
                assunto = "NOTIFICACAO DE ATUALIZACAO DE CADASTRO";

            var email = ComunicadosEspeciaisRowHelpers.FirstEmail(row);
            if (string.IsNullOrWhiteSpace(empresa) || !ComunicadosEspeciaisRowHelpers.HasAnyContact(row, emailOnly))
                continue;

            var contact = ComunicadosEspeciaisRowHelpers.ExtractContactInfo(row, emailOnly);
            var codigo = Guid.NewGuid().ToString("N");
            var values = ComunicadosEspeciaisVariableResolver.Resolve(
                template.Variables,
                row,
                _ndi,
                new ComunicadosEspeciaisVariableResolveOptions { PreviewMode = false });

            if (values.TryGetValue("operadora", out var op) && string.IsNullOrWhiteSpace(op))
                values["operadora"] = operadora;
            if (values.TryGetValue("assunto", out var sub) && string.IsNullOrWhiteSpace(sub))
                values["assunto"] = assunto;

            var html = ComunicadosEspeciaisTemplateHtml.Render(template.HtmlBody, values);

            result.Add(new ComunicadosEspeciaisReleaseItem(
                codigo,
                "COMUNICADO",
                empresa,
                null,
                null,
                email,
                html,
                "CA" + codigo,
                string.IsNullOrWhiteSpace(operadora) ? "HAPVIDA" : operadora,
                _ndi.RemetenteComunicado,
                assunto,
                contact));
        }

        return result;
    }

    private IReadOnlyList<ComunicadosEspeciaisReleaseItem> BuildGenericLayout(
        ComunicadoEspecialActiveTemplateDto template,
        string apelido,
        IReadOnlyList<SheetRow> rows,
        bool emailOnly)
    {
        var result = new List<ComunicadosEspeciaisReleaseItem>();
        foreach (var row in rows)
        {
            var email = ComunicadosEspeciaisRowHelpers.FirstEmail(row);
            if (!ComunicadosEspeciaisRowHelpers.HasAnyContact(row, emailOnly))
                continue;

            var empresa = ComunicadosEspeciaisRowHelpers.SheetValue(row, -1, "EMPRESA", "RAZAOSOCIAL", "NOMEEMPRESA", "NOMEDAEMPRESA");
            if (string.IsNullOrWhiteSpace(empresa))
                empresa = email;

            var contact = ComunicadosEspeciaisRowHelpers.ExtractContactInfo(row, emailOnly);
            var codigo = Guid.NewGuid().ToString("N");
            var values = ComunicadosEspeciaisVariableResolver.Resolve(
                template.Variables,
                row,
                _ndi,
                new ComunicadosEspeciaisVariableResolveOptions { PreviewMode = false });

            var operadora = ComunicadosEspeciaisRowHelpers.ResolveOperadora(row, _ndi);
            var html = ComunicadosEspeciaisTemplateHtml.Render(template.HtmlBody, values);
            var subjectTemplate = template.Subject;
            if (string.IsNullOrWhiteSpace(subjectTemplate))
                subjectTemplate = "COMUNICADO {{operadora}}";
            var subject = ComunicadosEspeciaisTemplateHtml.Render(subjectTemplate, values);
            if (string.IsNullOrWhiteSpace(subject) || subject.Contains("{{", StringComparison.Ordinal))
                subject = "COMUNICADO " + operadora;

            var cnpj = ComunicadosEspeciaisRowHelpers.SheetValue(row, -1, "CPF", "CNPJ", "CPFCNPJ", "CPFCNPJ");
            var dataRef = ComunicadosEspeciaisRowHelpers.ParseDate(
                ComunicadosEspeciaisRowHelpers.SheetValue(row, -1, "DATA", "DATAREF", "DATAREFERENCIA"));

            result.Add(new ComunicadosEspeciaisReleaseItem(
                codigo,
                apelido,
                empresa,
                string.IsNullOrWhiteSpace(cnpj) ? null : cnpj,
                dataRef,
                email,
                html,
                _ndi.Prefixo + codigo,
                operadora,
                _ndi.RemetenteNotificacao,
                subject,
                contact));
        }

        return result;
    }
}
