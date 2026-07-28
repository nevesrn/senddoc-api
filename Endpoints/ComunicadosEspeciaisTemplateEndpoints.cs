using Microsoft.Data.SqlClient;
using SendDoc.Api.Services.ComunicadosEspeciaisImport;

namespace SendDoc.Api;

public static class ComunicadosEspeciaisTemplateEndpoints
{
    public static void MapComunicadosEspeciaisTemplateEndpoints(this WebApplication app)
    {
        app.MapGet("/api/comunicados-especiais/templates", async (
            HttpContext ctx,
            IComunicadosEspeciaisTemplateService svc,
            string? tipo,
            CancellationToken ct) =>
        {
            if (!ComunicadosEspeciaisAccess.CanManageTemplates(ctx.User))
                return Results.Forbid();

            try
            {
                var items = await svc.ListAsync(tipo, ct);
                return Results.Ok(items);
            }
            catch (SqlException ex) when (ex.Number is 208 or 4060)
            {
                return Results.Problem(
                    detail: "Tabela ComunicadoEspecial_Template nao encontrada. Execute sql/2026-06-17_create_comunicadoespecial_template.sql.",
                    title: "database_error",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapGet("/api/comunicados-especiais/templates/variables/{tipo}", (
            HttpContext ctx,
            IComunicadosEspeciaisTemplateService svc,
            string tipo) =>
        {
            if (!ComunicadosEspeciaisAccess.CanManageTemplates(ctx.User))
                return Results.Forbid();

            try
            {
                var normalized = ComunicadosEspeciaisImportValidator.NormalizeTipo(tipo);
                var variables = svc.GetDefaultVariables(tipo);
                return Results.Ok(new
                {
                    tipo = normalized,
                    sheetColumns = ComunicadosEspeciaisSpreadsheetSchema.GetDataColumnNames(tipo),
                    contactColumns = ComunicadosEspeciaisSpreadsheetSchema.ContactColumns,
                    placeholders = variables.Select(v => v.Placeholder).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                    variables
                });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapPost("/api/comunicados-especiais/templates/parse-xlsx-headers", async (
            HttpContext ctx,
            IComunicadosEspeciaisTemplateService svc,
            CancellationToken ct) =>
        {
            if (!ComunicadosEspeciaisAccess.CanManageTemplates(ctx.User))
                return Results.Forbid();

            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { message = "multipart_required" });

            var form = await ctx.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { message = "file_required" });

            await using var uploadStream = file.OpenReadStream();
            using var ms = new MemoryStream();
            await uploadStream.CopyToAsync(ms, ct);

            try
            {
                var variables = svc.VariablesFromXlsxHeaders(ms.ToArray());
                return Results.Ok(new
                {
                    columns = variables.Select(v => v.ColumnName).ToList(),
                    placeholders = variables.Select(v => v.Placeholder).ToList(),
                    variables
                });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapGet("/api/comunicados-especiais/templates/images", async (
            HttpContext ctx,
            IComunicadosEspeciaisTemplateImageService imageSvc,
            CancellationToken ct) =>
        {
            if (!ComunicadosEspeciaisAccess.CanManageTemplates(ctx.User))
                return Results.Forbid();

            var publicBaseUrl = ResolveTemplatePublicBaseUrl(ctx);
            var previewBaseUrl = ResolveTemplatePreviewBaseUrl(ctx);
            var items = await imageSvc.ListAsync(publicBaseUrl, previewBaseUrl, ct);
            return Results.Ok(items);
        }).RequireAuthorization();

        app.MapPost("/api/comunicados-especiais/templates/images", async (
            HttpContext ctx,
            IComunicadosEspeciaisTemplateImageService imageSvc,
            CancellationToken ct) =>
        {
            if (!ComunicadosEspeciaisAccess.CanManageTemplates(ctx.User))
                return Results.Forbid();

            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { message = "multipart_required" });

            var form = await ctx.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { message = "file_required" });

            try
            {
                var publicBaseUrl = ResolveTemplatePublicBaseUrl(ctx);
                var previewBaseUrl = ResolveTemplatePreviewBaseUrl(ctx);
                var uploaded = await imageSvc.UploadAsync(file, publicBaseUrl, previewBaseUrl, ct);
                return Results.Ok(new
                {
                    location = uploaded.Url,
                    url = uploaded.Url,
                    previewUrl = uploaded.PreviewUrl,
                    fileName = uploaded.FileName,
                    relativePath = uploaded.RelativePath
                });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapDelete("/api/comunicados-especiais/templates/images/{fileName}", async (
            HttpContext ctx,
            string fileName,
            IComunicadosEspeciaisTemplateImageService imageSvc,
            CancellationToken ct) =>
        {
            if (!ComunicadosEspeciaisAccess.CanManageTemplates(ctx.User))
                return Results.Forbid();

            var ok = await imageSvc.DeleteAsync(fileName, ct);
            return ok ? Results.NoContent() : Results.NotFound();
        }).RequireAuthorization();

        app.MapGet("/api/comunicados-especiais/templates/{templateId:guid}", async (
            HttpContext ctx,
            Guid templateId,
            IComunicadosEspeciaisTemplateService svc,
            CancellationToken ct) =>
        {
            if (!ComunicadosEspeciaisAccess.CanManageTemplates(ctx.User))
                return Results.Forbid();

            var item = await svc.GetAsync(templateId, ct);
            return item is null ? Results.NotFound() : Results.Ok(item);
        }).RequireAuthorization();

        app.MapPost("/api/comunicados-especiais/templates", async (
            HttpContext ctx,
            ComunicadoEspecialTemplateSaveRequest request,
            IComunicadosEspeciaisTemplateService svc,
            CancellationToken ct) =>
        {
            if (!ComunicadosEspeciaisAccess.CanManageTemplates(ctx.User))
                return Results.Forbid();

            var user = ctx.User?.Identity?.Name ?? "desconhecido";
            try
            {
                var created = await svc.CreateAsync(request, user, ct);
                return Results.Ok(created);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapPut("/api/comunicados-especiais/templates/{templateId:guid}", async (
            HttpContext ctx,
            Guid templateId,
            ComunicadoEspecialTemplateSaveRequest request,
            IComunicadosEspeciaisTemplateService svc,
            CancellationToken ct) =>
        {
            if (!ComunicadosEspeciaisAccess.CanManageTemplates(ctx.User))
                return Results.Forbid();

            var user = ctx.User?.Identity?.Name ?? "desconhecido";
            try
            {
                var updated = await svc.UpdateAsync(templateId, request, user, ct);
                return updated is null ? Results.NotFound() : Results.Ok(updated);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapPost("/api/comunicados-especiais/templates/{templateId:guid}/activate", async (
            HttpContext ctx,
            Guid templateId,
            IComunicadosEspeciaisTemplateService svc,
            CancellationToken ct) =>
        {
            if (!ComunicadosEspeciaisAccess.CanManageTemplates(ctx.User))
                return Results.Forbid();

            var user = ctx.User?.Identity?.Name ?? "desconhecido";
            var ok = await svc.ActivateAsync(templateId, user, ct);
            return ok ? Results.Ok(new { activated = true }) : Results.NotFound();
        }).RequireAuthorization();

        app.MapDelete("/api/comunicados-especiais/templates/{templateId:guid}", async (
            HttpContext ctx,
            Guid templateId,
            IComunicadosEspeciaisTemplateService svc,
            CancellationToken ct) =>
        {
            if (!ComunicadosEspeciaisAccess.CanManageTemplates(ctx.User))
                return Results.Forbid();

            try
            {
                var ok = await svc.DeleteAsync(templateId, ct);
                return ok ? Results.NoContent() : Results.NotFound();
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapPost("/api/comunicados-especiais/templates/preview", async (
            HttpContext ctx,
            ComunicadoEspecialTemplatePreviewRequest request,
            IComunicadosEspeciaisTemplateService svc,
            CancellationToken ct) =>
        {
            if (!ComunicadosEspeciaisAccess.CanManageTemplates(ctx.User))
                return Results.Forbid();

            try
            {
                var preview = await svc.PreviewAsync(request, ct);
                return Results.Ok(preview);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapPost("/api/comunicados-especiais/templates/{templateId:guid}/test-xlsx", async (
            HttpContext ctx,
            Guid templateId,
            IComunicadosEspeciaisTemplateService svc,
            CancellationToken ct) =>
        {
            if (!ComunicadosEspeciaisAccess.CanManageTemplates(ctx.User))
                return Results.Forbid();

            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { message = "multipart_required" });

            var form = await ctx.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { message = "file_required" });

            var rowIndex = 0;
            if (int.TryParse(form["rowIndex"].ToString(), out var parsed))
                rowIndex = parsed;

            await using var uploadStream = file.OpenReadStream();
            using var ms = new MemoryStream();
            await uploadStream.CopyToAsync(ms, ct);

            try
            {
                var preview = await svc.PreviewFromXlsxAsync(templateId, ms.ToArray(), rowIndex, ct);
                return Results.Ok(preview);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();
    }

    private static string ResolveTemplatePublicBaseUrl(HttpContext ctx)
    {
        var configured = ctx.RequestServices
            .GetRequiredService<IConfiguration>()["ComunicadosEspeciaisTemplates:PublicBaseUrl"];
        if (!string.IsNullOrWhiteSpace(configured))
            return configured.TrimEnd('/');

        return ResolveTemplatePreviewBaseUrl(ctx);
    }

    private static string ResolveTemplatePreviewBaseUrl(HttpContext ctx) =>
        $"{ctx.Request.Scheme}://{ctx.Request.Host}".TrimEnd('/');
}
