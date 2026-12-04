using Microsoft.Data.SqlClient;
using SendDoc.Api.Services;
using SendDoc.Api.Services.ComunicadosEspeciaisImport;
using SendDoc.Api.Services.Telegramas;

namespace SendDoc.Api;

public static class TelegramaEndpoints
{
    public static void MapTelegramaEndpoints(this WebApplication app)
    {
        MapTemplates(app);
        MapEnvios(app);
    }

    private static void MapTemplates(WebApplication app)
    {
        app.MapGet("/api/telegramas/templates", async (
            HttpContext ctx,
            ITelegramaTemplateService svc,
            string? tipo,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            try
            {
                return Results.Ok(await svc.ListAsync(tipo, ct));
            }
            catch (SqlException ex) when (ex.Number is 208 or 4060)
            {
                return Results.Problem(
                    detail: "Tabela Telegrama_Template nao encontrada. Execute sql/2026-08-17_create_telegrama_tables.sql.",
                    title: "database_error",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapGet("/api/telegramas/templates/{templateId:guid}", async (
            HttpContext ctx,
            Guid templateId,
            ITelegramaTemplateService svc,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            var item = await svc.GetAsync(templateId, ct);
            return item is null ? Results.NotFound() : Results.Ok(item);
        }).RequireAuthorization();

        app.MapPost("/api/telegramas/templates", async (
            HttpContext ctx,
            ComunicadoEspecialTemplateSaveRequest request,
            ITelegramaTemplateService svc,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            try
            {
                return Results.Ok(await svc.CreateAsync(request, UserName(ctx), ct));
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapPut("/api/telegramas/templates/{templateId:guid}", async (
            HttpContext ctx,
            Guid templateId,
            ComunicadoEspecialTemplateSaveRequest request,
            ITelegramaTemplateService svc,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            try
            {
                var updated = await svc.UpdateAsync(templateId, request, UserName(ctx), ct);
                return updated is null ? Results.NotFound() : Results.Ok(updated);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapPost("/api/telegramas/templates/{templateId:guid}/activate", async (
            HttpContext ctx,
            Guid templateId,
            ITelegramaTemplateService svc,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            var ok = await svc.ActivateAsync(templateId, UserName(ctx), ct);
            return ok ? Results.Ok(new { activated = true }) : Results.NotFound();
        }).RequireAuthorization();

        app.MapDelete("/api/telegramas/templates/{templateId:guid}", async (
            HttpContext ctx,
            Guid templateId,
            ITelegramaTemplateService svc,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            var ok = await svc.DeleteAsync(templateId, ct);
            return ok ? Results.NoContent() : Results.NotFound();
        }).RequireAuthorization();

        app.MapPost("/api/telegramas/templates/preview", async (
            HttpContext ctx,
            ComunicadoEspecialTemplatePreviewRequest request,
            ITelegramaTemplateService svc,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            try
            {
                return Results.Ok(await svc.PreviewAsync(request, ct));
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapPost("/api/telegramas/templates/{templateId:guid}/test-xlsx", async (
            HttpContext ctx,
            Guid templateId,
            ITelegramaTemplateService svc,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { message = "multipart_required" });

            var form = await ctx.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { message = "file_required" });

            var rowIndex = int.TryParse(form["rowIndex"].ToString(), out var parsed) ? parsed : 0;
            await using var upload = file.OpenReadStream();
            using var ms = new MemoryStream();
            await upload.CopyToAsync(ms, ct);
            try
            {
                return Results.Ok(await svc.PreviewFromXlsxAsync(templateId, ms.ToArray(), rowIndex, ct));
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapPost("/api/telegramas/templates/parse-xlsx-headers", async (
            HttpContext ctx,
            ITelegramaTemplateService svc,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { message = "multipart_required" });

            var form = await ctx.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { message = "file_required" });

            await using var upload = file.OpenReadStream();
            using var ms = new MemoryStream();
            await upload.CopyToAsync(ms, ct);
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

        app.MapGet("/api/telegramas/templates/images", async (
            HttpContext ctx,
            IComunicadosEspeciaisTemplateImageService imageSvc,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            var publicBaseUrl = ResolvePublicBaseUrl(ctx);
            var previewBaseUrl = $"{ctx.Request.Scheme}://{ctx.Request.Host}".TrimEnd('/');
            return Results.Ok(await imageSvc.ListAsync(publicBaseUrl, previewBaseUrl, ct));
        }).RequireAuthorization();

        app.MapPost("/api/telegramas/templates/images", async (
            HttpContext ctx,
            IComunicadosEspeciaisTemplateImageService imageSvc,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { message = "multipart_required" });

            var form = await ctx.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { message = "file_required" });

            try
            {
                var publicBaseUrl = ResolvePublicBaseUrl(ctx);
                var previewBaseUrl = $"{ctx.Request.Scheme}://{ctx.Request.Host}".TrimEnd('/');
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

        app.MapDelete("/api/telegramas/templates/images/{fileName}", async (
            HttpContext ctx,
            string fileName,
            IComunicadosEspeciaisTemplateImageService imageSvc,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            var ok = await imageSvc.DeleteAsync(fileName, ct);
            return ok ? Results.NoContent() : Results.NotFound();
        }).RequireAuthorization();
    }

    private static void MapEnvios(WebApplication app)
    {
        app.MapGet("/api/telegramas", async (
            HttpContext ctx,
            TelegramaSendService svc,
            string? q,
            int? page,
            int? pageSize,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            try
            {
                var (items, total) = await svc.ListAsync(q, page ?? 1, pageSize ?? 20, ct);
                return Results.Ok(new { items, total, page = page ?? 1, pageSize = pageSize ?? 20 });
            }
            catch (SqlException ex) when (ex.Number is 208 or 4060)
            {
                return Results.Problem(
                    detail: "Tabelas Telegrama_* nao encontradas. Execute sql/2026-08-17_create_telegrama_tables.sql.",
                    title: "database_error",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapGet("/api/telegramas/dashboard", async (
            HttpContext ctx,
            TelegramaSendService svc,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            try
            {
                return Results.Ok(await svc.DashboardAsync(ct));
            }
            catch (SqlException ex) when (ex.Number is 208 or 4060)
            {
                return Results.Ok(new { total = 0, emails = 0, whatsApp = 0, lotes = 0 });
            }
        }).RequireAuthorization();

        app.MapPost("/api/telegramas/avulso", async (
            HttpContext ctx,
            TelegramaAvulsoRequest request,
            TelegramaSendService svc,
            PortalUserEventLogger portalEvents,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            try
            {
                var data = await svc.SendAvulsoAsync(request, UserName(ctx), ct);
                await portalEvents.LogAsync(ctx, PortalUserEventLogger.TelegramaAvulso, ct: ct);
                return Results.Ok(data);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapPost("/api/telegramas/import", async (
            HttpContext ctx,
            TelegramaSendService svc,
            PortalUserEventLogger portalEvents,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { message = "multipart_required" });

            var form = await ctx.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { message = "file_required" });

            Guid? templateId = Guid.TryParse(form["templateId"].ToString(), out var tid) ? tid : null;
            var tipo = form["tipo"].ToString();
            await using var upload = file.OpenReadStream();
            using var ms = new MemoryStream();
            await upload.CopyToAsync(ms, ct);
            try
            {
                var data = await svc.ImportDraftAsync(templateId, tipo, file.FileName, ms.ToArray(), UserName(ctx), ct);
                await portalEvents.LogAsync(ctx, PortalUserEventLogger.TelegramaImport, detail: string.IsNullOrWhiteSpace(tipo) ? null : "tipo=" + tipo, ct: ct);
                return Results.Ok(data);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapPost("/api/telegramas/import/{draftId:guid}/release", async (
            HttpContext ctx,
            Guid draftId,
            TelegramaSendService svc,
            PortalUserEventLogger portalEvents,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            try
            {
                var data = await svc.ReleaseDraftAsync(draftId, UserName(ctx), ct);
                await portalEvents.LogAsync(ctx, PortalUserEventLogger.TelegramaRelease, ct: ct);
                return Results.Ok(data);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapDelete("/api/telegramas/import/{draftId:guid}", async (
            HttpContext ctx,
            Guid draftId,
            TelegramaSendService svc,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            await svc.CancelDraftAsync(draftId, ct);
            return Results.NoContent();
        }).RequireAuthorization();

        app.MapPut("/api/telegramas/{id:long}/whatsapp", async (
            HttpContext ctx,
            long id,
            TelegramaWhatsAppPhoneRequest body,
            TelegramaWhatsAppService svc,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            try
            {
                await svc.SavePhoneAsync(id, body.Telefone ?? "", ct);
                return Results.Ok(new { saved = true });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapPost("/api/telegramas/{id:long}/whatsapp/start", async (
            HttpContext ctx,
            long id,
            TelegramaWhatsAppService svc,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            try
            {
                await svc.StartAsync(id, ct);
                return Results.Ok(new { started = true });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapGet("/api/telegramas/certificado", async (
            HttpContext ctx,
            string file,
            TelegramaCertificateService certSvc,
            CancellationToken ct) =>
        {
            if (!TelegramaAccess.CanAccess(ctx.User))
                return Results.Forbid();
            try
            {
                return await certSvc.GenerateAsync(file, ct);
            }
            catch (SqlException ex) when (ex.Number is 208 or 4060)
            {
                return Results.Problem(
                    detail: "Tabelas Telegrama_* nao encontradas. Execute sql/2026-08-17_create_telegrama_tables.sql.",
                    title: "database_error",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();
    }

    private static string UserName(HttpContext ctx) => ctx.User?.Identity?.Name ?? "desconhecido";

    private static string ResolvePublicBaseUrl(HttpContext ctx)
    {
        var configured = ctx.RequestServices.GetRequiredService<IConfiguration>()["ComunicadosEspeciaisTemplates:PublicBaseUrl"];
        if (!string.IsNullOrWhiteSpace(configured))
            return configured.TrimEnd('/');
        return $"{ctx.Request.Scheme}://{ctx.Request.Host}".TrimEnd('/');
    }
}

public sealed record TelegramaWhatsAppPhoneRequest(string? Telefone);
