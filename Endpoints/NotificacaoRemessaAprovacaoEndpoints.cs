using SendDoc.Api.Services.HapvidaBoletos;
using SendDoc.Api.Services.HapvidaNotificacao;

namespace SendDoc.Api;

public static class NotificacaoRemessaAprovacaoEndpoints
{
    public static void MapNotificacaoRemessaAprovacaoEndpoints(this WebApplication app)
    {
        app.MapGet("/api/hapvida-notificacao/remessas", async (
            HttpContext ctx,
            INotificacaoRemessaAprovacaoService svc,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanGeneratePdf(ctx.User))
                return Results.Forbid();

            var q = ctx.Request.Query["q"].ToString();
            var tipo = ctx.Request.Query["tipo"].ToString();
            var status = ctx.Request.Query["status"].ToString();
            var downloadDe = ParseQueryDate(ctx.Request.Query["downloadDe"].ToString());
            var downloadAte = ParseQueryDate(ctx.Request.Query["downloadAte"].ToString());
            int.TryParse(ctx.Request.Query["page"], out var page);
            int.TryParse(ctx.Request.Query["pageSize"], out var pageSize);
            if (page <= 0) page = 1;
            if (pageSize <= 0) pageSize = 50;

            try
            {
                var data = await svc.ListarAsync(q, tipo, status, downloadDe, downloadAte, page, pageSize, ct);
                return Results.Ok(data);
            }
            catch (Exception ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapGet("/api/hapvida-notificacao/remessas/{nuRemessa}/{nuArquivo}", async (
            HttpContext ctx,
            string nuRemessa,
            string nuArquivo,
            INotificacaoRemessaAprovacaoService svc,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanGeneratePdf(ctx.User))
                return Results.Forbid();

            try
            {
                var data = await svc.ObterAsync(nuRemessa, nuArquivo, ct);
                return data is null
                    ? Results.NotFound(new { message = "Remessa/arquivo nao encontrado." })
                    : Results.Ok(data);
            }
            catch (Exception ex)
            {
                return Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        MapAcao(app, "aprovar", (svc, nu, arq, op, _, ct) => svc.AprovarAsync(nu, arq, op, ct));
        MapAcao(app, "rejeitar", async (svc, nu, arq, op, ctx, ct) =>
        {
            var body = await ReadMensagemAsync(ctx, ct);
            return await svc.RejeitarAsync(nu, arq, body?.Mensagem, op, ct);
        });
        MapAcao(app, "liberar-envio", (svc, nu, arq, op, _, ct) => svc.LiberarEnvioAsync(nu, arq, op, ct));
        MapAcao(app, "reprocessar", (svc, nu, arq, op, _, ct) => svc.ReprocessarSplitAsync(nu, arq, op, ct));
    }

    private static void MapAcao(
        WebApplication app,
        string acao,
        Func<INotificacaoRemessaAprovacaoService, string, string, string, HttpContext, CancellationToken, Task<object>> handler)
    {
        app.MapPost("/api/hapvida-notificacao/remessas/{nuRemessa}/{nuArquivo}/" + acao, async (
            HttpContext ctx,
            string nuRemessa,
            string nuArquivo,
            INotificacaoRemessaAprovacaoService svc,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanGeneratePdf(ctx.User))
                return Results.Forbid();

            var operador = HapvidaBoletosAccess.GetUserEmail(ctx.User);
            if (string.IsNullOrWhiteSpace(operador)) operador = "portal";

            try
            {
                var data = await handler(svc, nuRemessa, nuArquivo, operador, ctx, ct);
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

    private static async Task<NotificacaoMensagemRequest?> ReadMensagemAsync(HttpContext ctx, CancellationToken ct)
    {
        if (ctx.Request.ContentLength is null or 0) return null;
        try
        {
            return await ctx.Request.ReadFromJsonAsync<NotificacaoMensagemRequest>(ct);
        }
        catch
        {
            return null;
        }
    }

    private sealed record NotificacaoMensagemRequest(string? Mensagem);

    private static DateTime? ParseQueryDate(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateTime.TryParse(raw, out var dt) ? dt.Date : null;
    }
}
