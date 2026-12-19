using SendDoc.Api.Services;
using SendDoc.Api.Services.HapvidaBoletos;

namespace SendDoc.Api;

internal sealed record BulkStatusRequest(string[]? NuRemessas);

public static class HapvidaRemessaAprovacaoEndpoints
{
    public static void MapHapvidaRemessaAprovacaoEndpoints(this WebApplication app)
    {
        app.MapGet("/api/hapvida-boletos/grafica/ping", async (
            HttpContext ctx,
            IHapvidaGraficaClient grafica,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanGeneratePdf(ctx.User))
                return Results.Forbid();

            if (!grafica.IsConfigured)
                return Results.Ok(new { configured = false, tokenOk = false, message = "HapvidaGrafica incompleta no appsettings." });

            try
            {
                var ping = await grafica.PingAsync(ct);
                return Results.Ok(ping);
            }
            catch (Exception ex)
            {
                return Results.Ok(new { configured = true, tokenOk = false, message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapGet("/api/hapvida-boletos/remessas", async (
            HttpContext ctx,
            IHapvidaRemessaAprovacaoService svc,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanGeneratePdf(ctx.User))
                return Results.Forbid();

            var q = ctx.Request.Query["q"].ToString();
            var tipo = ctx.Request.Query["tipo"].ToString();
            var status = ctx.Request.Query["status"].ToString();
            var vencimentoDe = ParseQueryDate(ctx.Request.Query["vencimentoDe"].ToString());
            var vencimentoAte = ParseQueryDate(ctx.Request.Query["vencimentoAte"].ToString());
            var downloadDe = ParseQueryDate(ctx.Request.Query["downloadDe"].ToString());
            var downloadAte = ParseQueryDate(ctx.Request.Query["downloadAte"].ToString());
            int.TryParse(ctx.Request.Query["page"], out var page);
            int.TryParse(ctx.Request.Query["pageSize"], out var pageSize);
            if (page <= 0) page = 1;
            if (pageSize <= 0) pageSize = 50;

            try
            {
                var data = await svc.ListarAsync(q, tipo, status, vencimentoDe, vencimentoAte, downloadDe, downloadAte, page, pageSize, ct);
                return Results.Ok(data);
            }
            catch (Exception ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapGet("/api/hapvida-boletos/resumo", async (
            HttpContext ctx,
            IHapvidaRemessaAprovacaoService svc,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanGeneratePdf(ctx.User))
                return Results.Forbid();

            var hoje = DateTime.Today;
            var inicioMes = new DateTime(hoje.Year, hoje.Month, 1);
            var fimMes = inicioMes.AddMonths(1).AddDays(-1);
            var desde = ParseQueryDate(ctx.Request.Query["desde"].ToString()) ?? inicioMes;
            var ate = ParseQueryDate(ctx.Request.Query["ate"].ToString()) ?? fimMes;
            var produto = ctx.Request.Query["produto"].ToString();
            try
            {
                var data = await svc.ResumoIndividualAsync(desde, ate, produto, ct);
                return Results.Ok(data);
            }
            catch (Exception ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapGet("/api/hapvida-boletos/reenvios", async (
            HttpContext ctx,
            IHapvidaRemessaAprovacaoService svc,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanGeneratePdf(ctx.User))
                return Results.Forbid();

            var hoje = DateTime.Today;
            var inicioMes = new DateTime(hoje.Year, hoje.Month, 1);
            var fimMes = inicioMes.AddMonths(1).AddDays(-1);
            var desde = ParseQueryDate(ctx.Request.Query["desde"].ToString()) ?? inicioMes;
            var ate = ParseQueryDate(ctx.Request.Query["ate"].ToString()) ?? fimMes;
            var tipo = ctx.Request.Query["tipo"].ToString();
            try
            {
                var data = await svc.ResumoReenviosAsync(desde, ate, tipo, ct);
                return Results.Ok(data);
            }
            catch (Exception ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapGet("/api/hapvida-boletos/remessas/{nuRemessa}", async (
            HttpContext ctx,
            string nuRemessa,
            IHapvidaRemessaAprovacaoService svc,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanGeneratePdf(ctx.User))
                return Results.Forbid();

            try
            {
                var data = await svc.ObterAsync(nuRemessa, ct);
                return data is null ? Results.NotFound(new { message = "Remessa nao encontrada." }) : Results.Ok(data);
            }
            catch (Exception ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapPost("/api/hapvida-boletos/remessas/{nuRemessa}/pdfs", async (
            HttpContext ctx,
            string nuRemessa,
            IHapvidaRemessaAprovacaoService svc,
            PortalUserEventLogger portalEvents,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanGeneratePdf(ctx.User))
                return Results.Forbid();
            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { message = "multipart_required" });

            var form = await ctx.Request.ReadFormAsync(ct);
            var tpEnvio = form["tpEnvio"].ToString();
            if (!int.TryParse(form["tpEspecie"].ToString(), out var tpEspecie))
                return Results.BadRequest(new { message = "tpEspecie invalido." });
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { message = "Envie o arquivo PDF." });

            var operador = HapvidaBoletosAccess.GetUserEmail(ctx.User);
            if (string.IsNullOrWhiteSpace(operador)) operador = "portal";

            try
            {
                var data = await svc.EnviarPdfAsync(nuRemessa, tpEnvio, tpEspecie, operador, file, ct);
                await portalEvents.LogAsync(ctx, PortalUserEventLogger.HapvidaPdf, detail: "remessa=" + nuRemessa, ct: ct);
                return Results.Ok(data);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (Exception ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization().DisableAntiforgery();

        app.MapPost("/api/hapvida-boletos/remessas/pdfs/bulk", async (
            HttpContext ctx,
            IHapvidaRemessaAprovacaoService svc,
            PortalUserEventLogger portalEvents,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanGeneratePdf(ctx.User))
                return Results.Forbid();
            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { message = "multipart_required" });

            var form = await ctx.Request.ReadFormAsync(ct);
            var files = form.Files.GetFiles("files");
            if (files.Count == 0)
            {
                var single = form.Files.GetFile("file");
                if (single is not null) files = [single];
            }
            if (files.Count == 0)
                return Results.BadRequest(new { message = "Envie um ou mais arquivos PDF." });

            var operador = HapvidaBoletosAccess.GetUserEmail(ctx.User);
            if (string.IsNullOrWhiteSpace(operador)) operador = "portal";

            try
            {
                var data = await svc.EnviarPdfsBulkAsync(operador, files, ct);
                await portalEvents.LogAsync(ctx, PortalUserEventLogger.HapvidaPdf, detail: "qtd=" + files.Count, ct: ct);
                return Results.Ok(data);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (Exception ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization().DisableAntiforgery();

        app.MapPost("/api/hapvida-boletos/remessas/{nuRemessa}/status", async (
            HttpContext ctx,
            string nuRemessa,
            IHapvidaRemessaAprovacaoService svc,
            PortalUserEventLogger portalEvents,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanGeneratePdf(ctx.User))
                return Results.Forbid();

            try
            {
                var data = await svc.SincronizarStatusAsync(nuRemessa, ct);
                await portalEvents.LogAsync(ctx, PortalUserEventLogger.HapvidaStatus, detail: "remessa=" + nuRemessa, ct: ct);
                return Results.Ok(data);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (Exception ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapPost("/api/hapvida-boletos/remessas/status/bulk", async (
            HttpContext ctx,
            IHapvidaRemessaAprovacaoService svc,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanGeneratePdf(ctx.User))
                return Results.Forbid();

            IReadOnlyList<string>? nums = null;
            if (ctx.Request.ContentLength > 0)
            {
                try
                {
                    var body = await ctx.Request.ReadFromJsonAsync<BulkStatusRequest>(ct);
                    nums = body?.NuRemessas;
                }
                catch
                {
                    /* body vazio = sincroniza pendencias */
                }
            }

            try
            {
                var data = await svc.SincronizarStatusBulkAsync(nums, ct);
                return Results.Ok(data);
            }
            catch (Exception ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapPost("/api/hapvida-boletos/remessas/{nuRemessa}/finalizar", async (
            HttpContext ctx,
            string nuRemessa,
            IHapvidaRemessaAprovacaoService svc,
            PortalUserEventLogger portalEvents,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanGeneratePdf(ctx.User))
                return Results.Forbid();

            var operador = HapvidaBoletosAccess.GetUserEmail(ctx.User);
            if (string.IsNullOrWhiteSpace(operador)) operador = "portal";

            try
            {
                var data = await svc.FinalizarAsync(nuRemessa, operador, ct);
                await portalEvents.LogAsync(ctx, PortalUserEventLogger.HapvidaFinalizar, detail: "remessa=" + nuRemessa, ct: ct);
                return Results.Ok(data);
            }
            catch (KeyNotFoundException ex)
            {
                return Results.NotFound(new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (Exception ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();
    }

    private static DateTime? ParseQueryDate(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateTime.TryParseExact(raw.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var dt)
            ? dt.Date
            : null;
    }
}
