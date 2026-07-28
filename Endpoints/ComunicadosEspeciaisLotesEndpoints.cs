using Dapper;
using Microsoft.Data.SqlClient;

namespace SendDoc.Api;

public sealed record ComunicadoEspecialLoteResumo(
    long LoteId,
    string FileName,
    string? Tipo,
    DateTime? DataEnvio,
    int Quantidade,
    int Enviados,
    int Entregues,
    int Abertos,
    int Cliques,
    int Falhas);

public static class ComunicadosEspeciaisLotesEndpoints
{
    private const string StatusEntregue = @"
LOWER(LTRIM(RTRIM(ISNULL(r.Status, '')))) IN ('delivery','delivered','entregue','open','aberto','click','clique','processed','pending')";

    private const string StatusAberto = @"
LOWER(LTRIM(RTRIM(ISNULL(r.Status, '')))) IN ('open','aberto','click','clique')";

    private const string StatusClique = @"
LOWER(LTRIM(RTRIM(ISNULL(r.Status, '')))) IN ('click','clique')";

    private const string StatusFalha = @"
(
    LOWER(LTRIM(RTRIM(ISNULL(r.Status, '')))) IN (
        'bounce','bounced','dropped','deferred','blocked',
        'spamreport','spam_report','unsubscribe','failed','failure','falha','error')
    OR LOWER(LTRIM(RTRIM(ISNULL(r.Status, '')))) LIKE '%bounce%'
    OR LOWER(LTRIM(RTRIM(ISNULL(r.Status, '')))) LIKE '%drop%'
)";

    public static void MapComunicadosEspeciaisLotesEndpoints(this WebApplication app)
    {
        app.MapGet("/api/comunicados-especiais/lotes", async (HttpContext ctx, IConfiguration cfg) =>
        {
            var qs = ctx.Request.Query;
            var q = (qs["q"].ToString() ?? "").Trim();
            var page = int.TryParse(qs["page"], out var p) && p > 0 ? p : 1;
            var pageSize = int.TryParse(qs["pageSize"], out var ps) && ps > 0 ? Math.Min(ps, 100) : 10;
            var offset = (page - 1) * pageSize;
            DateTime? fromDate = DateTime.TryParse(qs["from"], out var fromParsed) ? fromParsed.Date : null;
            DateTime? toDate = DateTime.TryParse(qs["to"], out var toParsed) ? toParsed.Date : null;

            var where = new System.Text.StringBuilder();
            var param = new DynamicParameters();
            param.Add("offset", offset);
            param.Add("pageSize", pageSize);

            const string importedAtExpr = @"
COALESCE(
    l.ImportedAt,
    (SELECT MIN(rx.SentAt)
     FROM dbo.ComunicadoEspecial_Registro rx WITH (NOLOCK)
     WHERE rx.LoteId = l.LoteId))";

            if (fromDate.HasValue)
            {
                where.Append($" AND CAST({importedAtExpr} AS DATE) >= @fromDate");
                param.Add("fromDate", fromDate.Value);
            }

            if (toDate.HasValue)
            {
                where.Append($" AND CAST({importedAtExpr} AS DATE) <= @toDate");
                param.Add("toDate", toDate.Value);
            }

            if (!string.IsNullOrWhiteSpace(q))
            {
                if (long.TryParse(q, out var loteId))
                {
                    where.Append(" AND (l.LoteId = @loteId OR l.FileName LIKE N'%' + @q + N'%')");
                    param.Add("loteId", loteId);
                }
                else
                {
                    where.Append(" AND l.FileName LIKE N'%' + @q + N'%'");
                }

                param.Add("q", q);
            }

            var sqlCount = $@"
SELECT COUNT_BIG(*)
FROM dbo.ComunicadoEspecial_Lote l WITH (NOLOCK)
WHERE 1=1{where};";

            var orderBy = fromDate.HasValue || toDate.HasValue
                ? "COALESCE(l.ImportedAt, MIN(r.SentAt)) ASC, l.LoteId ASC"
                : "l.LoteId DESC";

            var sqlPage = $@"
SELECT
    l.LoteId,
    l.FileName,
    MAX(l.Tipo) AS Tipo,
    COALESCE(l.ImportedAt, MIN(r.SentAt)) AS DataEnvio,
    COUNT(r.RegistroId) AS Quantidade,
    COUNT(r.RegistroId) AS Enviados,
    SUM(CASE WHEN r.RegistroId IS NOT NULL AND {StatusEntregue} THEN 1 ELSE 0 END) AS Entregues,
    SUM(CASE WHEN r.RegistroId IS NOT NULL AND {StatusAberto} THEN 1 ELSE 0 END) AS Abertos,
    SUM(CASE WHEN r.RegistroId IS NOT NULL AND {StatusClique} THEN 1 ELSE 0 END) AS Cliques,
    SUM(CASE WHEN r.RegistroId IS NOT NULL AND {StatusFalha} THEN 1 ELSE 0 END) AS Falhas
FROM dbo.ComunicadoEspecial_Lote l WITH (NOLOCK)
LEFT JOIN dbo.ComunicadoEspecial_Registro r WITH (NOLOCK) ON r.LoteId = l.LoteId
WHERE 1=1{where}
GROUP BY l.LoteId, l.FileName, l.ImportedAt
ORDER BY {orderBy}
OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY;";

            await using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
            var total = await conn.ExecuteScalarAsync<long>(sqlCount, param);
            var items = (await conn.QueryAsync<ComunicadoEspecialLoteResumo>(sqlPage, param)).ToList();

            return Results.Ok(new { items, total, page, pageSize, from = fromDate?.ToString("yyyy-MM-dd"), to = toDate?.ToString("yyyy-MM-dd") });
        }).RequireAuthorization();
    }
}
