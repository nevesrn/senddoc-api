using SendDoc.Api.Services;

namespace SendDoc.Api;

public static class BoletoLaudoEndpoints
{
    public static void MapBoletoLaudoEndpoints(this WebApplication app)
    {
        app.MapGet("/api/obrigacoes/detalhe", async (
            string? xid,
            string? vencimento,
            BoletoLaudoService laudo,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(xid))
                return Results.BadRequest(new { message = "xid_obrigatorio" });

            var venc = TryParseDate(vencimento);
            var (available, reason, detail) = await laudo.GetDetailAsync(xid, venc, ct);
            if (detail is null)
                return Results.NotFound(new { message = "Obrigacao nao encontrada.", reason });

            return Results.Ok(new
            {
                available,
                reason,
                xIdMessage = detail.XIdMessage,
                email = detail.Email,
                nome = detail.Nome,
                codigo = detail.Codigo,
                empresa = detail.Empresa,
                arquivoNome = detail.ArquivoNome,
                dtEnvio = detail.DtEnvio,
                dtVencimento = detail.DtVencimento,
                statusEnvio = detail.StatusEnvio,
                statusLabel = detail.StatusLabel,
                lastStatusAt = detail.LastStatusAt,
                events = detail.Events.Select(e => new
                {
                    e.EventType,
                    e.EventAt,
                    e.Email,
                    e.Ip,
                    e.UserAgent,
                    e.SgMessageId,
                    e.Reason,
                    e.BounceType,
                    e.SmtpStatus
                })
            });
        }).RequireAuthorization();

        app.MapGet("/api/obrigacoes/laudo/available", async (
            string? xid,
            string? vencimento,
            BoletoLaudoService laudo,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(xid))
                return Results.BadRequest(new { available = false, reason = "xid_obrigatorio" });

            var (available, reason, _) = await laudo.GetDetailAsync(xid, TryParseDate(vencimento), ct);
            return Results.Ok(new { available, reason });
        }).RequireAuthorization();

        app.MapPost("/api/obrigacoes/laudo", async (
            string? xid,
            string? vencimento,
            HttpContext ctx,
            BoletoLaudoService laudo,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(xid))
                return Results.BadRequest(new { message = "xid_obrigatorio" });

            var (pdf, fileName, error) = await laudo.GeneratePdfAsync(xid, TryParseDate(vencimento), ct);
            if (pdf is null)
                return Results.Json(new { message = error ?? "Laudo indisponivel." }, statusCode: StatusCodes.Status422UnprocessableEntity);

            ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{fileName}\"";
            return Results.File(pdf, "application/pdf", fileName);
        }).RequireAuthorization();
    }

    private static DateTime? TryParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (DateTime.TryParse(value, out var dt))
            return dt.Date;
        return null;
    }
}
