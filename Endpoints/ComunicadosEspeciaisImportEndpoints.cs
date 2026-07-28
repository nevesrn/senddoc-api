using System.Security.Claims;
using Microsoft.Data.SqlClient;
using SendDoc.Api.Services;
using SendDoc.Api.Services.ComunicadosEspeciaisImport;

namespace SendDoc.Api;

public static class ComunicadosEspeciaisImportEndpoints
{
    public static void MapComunicadosEspeciaisImportEndpoints(this WebApplication app)
    {
        app.MapPost("/api/comunicados-especiais/import", async (
            HttpContext ctx,
            IComunicadosEspeciaisImportService importSvc,
            CancellationToken ct) =>
        {
            if (!ComunicadosEspeciaisAccess.CanImport(ctx.User))
                return Results.Forbid();

            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { message = "multipart_required" });

            var form = await ctx.Request.ReadFormAsync(ct);
            var tipo = form["tipo"].ToString();
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { message = "file_required" });

            await using var uploadStream = file.OpenReadStream();
            using var ms = new MemoryStream();
            await uploadStream.CopyToAsync(ms, ct);
            var bytes = ms.ToArray();
            var importedBy = ctx.User?.Identity?.Name ?? "desconhecido";

            try
            {
                var (result, errors) = await importSvc.UploadAndValidateAsync(
                    tipo,
                    file.FileName,
                    bytes,
                    importedBy,
                    ct);

                if (result is null)
                    return Results.BadRequest(new { message = "validation_failed", errors });

                return Results.Ok(result);
            }
            catch (AzureBlobAccessException ex)
            {
                return Results.Problem(
                    detail: ex.Message,
                    title: "storage_error",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (SqlException ex) when (ex.Number is 208 or 4060)
            {
                return Results.Problem(
                    detail: "Tabela ComunicadoEspecial_ImportDraft nao encontrada. Execute sql/2026-06-17_create_comunicadoespecial_import_draft.sql no banco.",
                    title: "database_error",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
            catch (SqlException ex)
            {
                return Results.Problem(
                    detail: ex.Message,
                    title: "database_error",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
            catch (Exception ex)
            {
                return Results.Problem(
                    detail: ex.Message,
                    title: "import_error",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapGet("/api/comunicados-especiais/import/layouts", async (
            HttpContext ctx,
            IComunicadosEspeciaisTemplateService templateSvc,
            CancellationToken ct) =>
        {
            if (!ComunicadosEspeciaisAccess.CanImport(ctx.User))
                return Results.Forbid();

            var templates = await templateSvc.ListAsync(null, ct);
            var legacy = new[]
            {
                new { value = "INADIMPLENCIA", label = "Carta de Inadimplencia" },
                new { value = "IMOTIVADO", label = "Carta de Rescisao imotivada" },
                new { value = "COMUNICADO", label = "Comunicados" }
            };
            var layouts = templates
                .Where(t => t.IsActive && !ComunicadosEspeciaisTemplateApelido.IsLegacyImportTipo(t.Tipo))
                .Select(t => new { value = t.Tipo, label = t.Nome, templateId = t.TemplateId })
                .OrderBy(t => t.label, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return Results.Ok(new { legacy, layouts });
        }).RequireAuthorization();

        app.MapGet("/api/comunicados-especiais/import/{draftId:guid}", async (
            Guid draftId,
            HttpContext ctx,
            IComunicadosEspeciaisImportService importSvc,
            CancellationToken ct) =>
        {
            if (!ComunicadosEspeciaisAccess.CanImport(ctx.User))
                return Results.Forbid();

            var draft = await importSvc.GetDraftAsync(draftId, ct);
            return draft is null ? Results.NotFound(new { message = "draft_not_found" }) : Results.Ok(draft);
        }).RequireAuthorization();

        app.MapDelete("/api/comunicados-especiais/import/{draftId:guid}", async (
            Guid draftId,
            HttpContext ctx,
            IComunicadosEspeciaisImportService importSvc,
            CancellationToken ct) =>
        {
            if (!ComunicadosEspeciaisAccess.CanImport(ctx.User))
                return Results.Forbid();

            var ok = await importSvc.CancelDraftAsync(draftId, ct);
            return ok ? Results.NoContent() : Results.NotFound(new { message = "draft_not_found" });
        }).RequireAuthorization();

        app.MapGet("/api/comunicados-especiais/import/{draftId:guid}/preview.pdf", async (
            Guid draftId,
            HttpContext ctx,
            IComunicadosEspeciaisImportService importSvc,
            CancellationToken ct) =>
        {
            if (!ComunicadosEspeciaisAccess.CanImport(ctx.User))
                return Results.Forbid();

            var pdf = await importSvc.GeneratePreviewPdfAsync(draftId, ct);
            if (pdf is null || pdf.Length == 0)
                return Results.Problem(
                    detail: "Falha ao gerar preview PDF. Verifique os templates em Resources/ComunicadosEspeciais.",
                    title: "preview_pdf_error",
                    statusCode: StatusCodes.Status500InternalServerError);

            return Results.File(pdf, "application/pdf", $"preview_{draftId:N}.pdf");
        }).RequireAuthorization();

        app.MapPost("/api/comunicados-especiais/import/{draftId:guid}/release", async (
            Guid draftId,
            HttpContext ctx,
            IComunicadosEspeciaisImportService importSvc,
            bool forceDuplicate = false,
            CancellationToken ct = default) =>
        {
            if (!ComunicadosEspeciaisAccess.CanImport(ctx.User))
                return Results.Forbid();

            var releasedBy = ctx.User?.Identity?.Name ?? "desconhecido";
            try
            {
                var (result, errors) = await importSvc.ReleaseDraftAsync(
                    draftId,
                    releasedBy,
                    forceDuplicate,
                    ct);
                if (result is null)
                    return Results.BadRequest(new { message = "release_failed", errors });

                return Results.Ok(result);
            }
            catch (AzureBlobAccessException ex)
            {
                return Results.Problem(
                    detail: ex.Message,
                    title: "storage_error",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (SqlException ex)
            {
                return Results.Problem(
                    detail: ex.Message,
                    title: "database_error",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
            catch (Exception ex)
            {
                return Results.Problem(
                    detail: ex.Message,
                    title: "release_error",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();
    }
}
