using SendDoc.Api.Services;
using SendDoc.Api.Services.HapvidaBoletos;

namespace SendDoc.Api;

public static class BoletoEmailArquivoEndpoints
{
    public static void MapBoletoEmailArquivoEndpoints(this WebApplication app)
    {
        app.MapGet("/api/hapvida-boletos/enviados-email", async (
            HttpContext ctx,
            BoletoEmailArquivoQuery query,
            string? desde,
            string? ate,
            string? status,
            string? q,
            int? page,
            int? pageSize,
            CancellationToken ct) =>
        {
            if (!HapvidaBoletosAccess.CanGeneratePdf(ctx.User))
                return Results.Forbid();

            var padrao = BoletoEmailArquivoQuery.PeriodoPadrao(DateTime.Today);
            DateTime dataDesde;
            DateTime dataAte;
            if (string.IsNullOrWhiteSpace(desde))
                dataDesde = padrao.Desde;
            else if (!BoletoEmailArquivoQuery.TryParseDate(desde, out dataDesde))
                return Results.BadRequest(new { message = "Data inicial inválida. Use yyyy-MM-dd." });

            if (string.IsNullOrWhiteSpace(ate))
                dataAte = padrao.Ate;
            else if (!BoletoEmailArquivoQuery.TryParseDate(ate, out dataAte))
                return Results.BadRequest(new { message = "Data final inválida. Use yyyy-MM-dd." });

            try
            {
                var data = await query.ListAsync(dataDesde, dataAte, status, q, page ?? 1, pageSize ?? 50, ct);
                return Results.Ok(new
                {
                    desde = data.Desde.ToString("yyyy-MM-dd"),
                    ate = data.Ate.ToString("yyyy-MM-dd"),
                    total = data.Total,
                    page = data.Page,
                    pageSize = data.PageSize,
                    arquivosNaJanela = data.ArquivosNaJanela,
                    arquivosEnviados = data.ArquivosEnviados,
                    arquivosPendentes = data.ArquivosPendentes,
                    arquivosProblema = data.ArquivosProblema,
                    boletosPrevistos = data.BoletosPrevistos,
                    boletosEnviados = data.BoletosEnviados,
                    boletosPendentes = data.BoletosPendentes,
                    boletosErros = data.BoletosErros,
                    items = data.Items.Select(r => new
                    {
                        arquivoId = r.ArquivoId,
                        arquivoNome = r.ArquivoNome,
                        vencimento = r.Vencimento?.ToString("yyyy-MM-dd"),
                        previstos = r.Previstos,
                        enviados = r.Enviados,
                        pendentes = r.Pendentes,
                        erros = r.Erros,
                        status = r.Status
                    })
                });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();
    }
}
