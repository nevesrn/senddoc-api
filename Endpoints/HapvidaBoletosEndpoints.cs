using Microsoft.Extensions.Options;
using SendDoc.Api.Services;
using SendDoc.Api.Services.HapvidaBoletos;

namespace SendDoc.Api;

public static class HapvidaBoletosEndpoints
{
    public static void MapHapvidaBoletosEndpoints(this WebApplication app)
    {
        app.MapGet("/api/hapvida-boletos/templates", async (
            HttpContext ctx,
            IHapvidaBoletosPsTemplateService svc,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanGeneratePdf(ctx.User))
                return Results.Forbid();

            var items = await svc.ListAsync(ct);
            return Results.Ok(new { items });
        }).RequireAuthorization();

        app.MapPost("/api/hapvida-boletos/templates", async (
            HttpContext ctx,
            IHapvidaBoletosPsTemplateService svc,
            IOptions<HapvidaBoletosOptions> options,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanUploadPsTemplate(ctx.User, options.Value.PsTemplateUploadAllowedEmail))
                return Results.Forbid();

            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { message = "multipart_required" });

            var form = await ctx.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { message = "Envie um arquivo .ps." });

            try
            {
                var item = await svc.UploadAsync(file, ct);
                return Results.Ok(item);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (Exception)
            {
                return Results.Json(new { message = "Falha ao gravar template no Azure Blob." }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).RequireAuthorization().DisableAntiforgery();

        app.MapGet("/api/hapvida-boletos/resource", async (
            HttpContext ctx,
            IHapvidaBoletosResourceService svc,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanGeneratePdf(ctx.User))
                return Results.Forbid();

            var status = await svc.GetStatusAsync(ct);
            return Results.Ok(status);
        }).RequireAuthorization();

        app.MapPost("/api/hapvida-boletos/resource", async (
            HttpContext ctx,
            IHapvidaBoletosResourceService svc,
            IOptions<HapvidaBoletosOptions> options,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanUploadPsTemplate(ctx.User, options.Value.PsTemplateUploadAllowedEmail))
                return Results.Forbid();

            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { message = "multipart_required" });

            var form = await ctx.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { message = $"Envie o arquivo {HapvidaBoletosResourceService.DefaultFileName}." });

            try
            {
                var item = await svc.UploadAsync(file, ct);
                return Results.Ok(item);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (Exception)
            {
                return Results.Json(
                    new { message = "Falha ao gravar hapvida_resource.txt no Azure Blob." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).RequireAuthorization().DisableAntiforgery();

        app.MapPost("/api/hapvida-boletos/resource/reload", async (
            HttpContext ctx,
            IHapvidaBoletosResourceService svc,
            IOptions<HapvidaBoletosOptions> options,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanUploadPsTemplate(ctx.User, options.Value.PsTemplateUploadAllowedEmail))
                return Results.Forbid();

            try
            {
                await svc.ReloadAsync(ct);
                var status = await svc.GetStatusAsync(ct);
                return Results.Ok(status);
            }
            catch (Exception)
            {
                return Results.Json(
                    new { message = "Falha ao recarregar hapvida_resource.txt." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }).RequireAuthorization();

        app.MapPost("/api/hapvida-boletos/generate-pdf", async (
            HttpContext ctx,
            IHapvidaBoletosPdfService svc,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanGeneratePdf(ctx.User))
                return Results.Forbid();

            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { message = "multipart_required" });

            var template = ctx.Request.Query["template"].ToString();
            var empresa = ctx.Request.Query["empresa"].ToString();
            if (string.IsNullOrWhiteSpace(empresa))
                empresa = null;

            var preprocessQuery = ctx.Request.Query["preprocess"].ToString();
            bool? preprocessOverride = null;
            if (preprocessQuery.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                preprocessQuery.Equals("1", StringComparison.OrdinalIgnoreCase))
                preprocessOverride = true;
            else if (preprocessQuery.Equals("false", StringComparison.OrdinalIgnoreCase) ||
                     preprocessQuery.Equals("0", StringComparison.OrdinalIgnoreCase))
                preprocessOverride = false;

            var form = await ctx.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { message = "Envie o arquivo TXT de boleto." });

            if (string.IsNullOrWhiteSpace(template))
                return Results.BadRequest(new { message = "Selecione o template." });

            try
            {
                var result = await svc.GenerateAsync(file, template, empresa, preprocessOverride, ct);
                return Results.File(result.PdfBytes, "application/pdf", result.OutputFileName);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (TimeoutException ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status504GatewayTimeout);
            }
            catch (Exception ex)
            {
                return Results.Json(
                    new { message = ex.Message, detail = ex.GetType().Name },
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization().DisableAntiforgery();
    }
}
