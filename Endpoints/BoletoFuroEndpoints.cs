using SendDoc.Api.Services;
using SendDoc.Api.Services.HapvidaBoletos;

namespace SendDoc.Api;

public static class BoletoFuroEndpoints
{
    public static void MapBoletoFuroEndpoints(this WebApplication app)
    {
        app.MapGet("/api/boleto-furos/status", (
            HttpContext ctx,
            BoletoFuroWorkerStatus status) =>
        {
            if (!HapvidaBoletosAccess.CanGeneratePdf(ctx.User))
                return Results.Forbid();

            return Results.Ok(status.Read());
        }).RequireAuthorization();

        app.MapGet("/api/boleto-furos", async (
            HttpContext ctx,
            BoletoFuroQuery query,
            BoletoFuroWorkerStatus status,
            DateTime? startDate,
            int? daysBefore,
            int? page,
            int? pageSize,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanGeneratePdf(ctx.User))
                return Results.Forbid();

            var data = await query.ListAsync(startDate, daysBefore, page ?? 1, pageSize ?? 50, ct);
            var worker = status.Read();
            return Results.Ok(new
            {
                startDate = data.StartDate.ToString("yyyy-MM-dd"),
                vencimentoAte = data.VencimentoAte.ToString("yyyy-MM-dd"),
                daysBefore = data.DaysBefore,
                alvoD8 = data.AlvoD8.ToString("yyyy-MM-dd"),
                total = data.Total,
                page = data.Page,
                pageSize = data.PageSize,
                items = data.Items,
                porArquivo = data.PorArquivo,
                worker
            });
        }).RequireAuthorization();
    }
}
