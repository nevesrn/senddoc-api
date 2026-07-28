using SendDoc.Api.Services.ProcessAnalysis;

namespace SendDoc.Api;

public static class ProcessAnalysisEndpoints
{
    public static void MapProcessAnalysisEndpoints(this WebApplication app)
    {
        app.MapGet("/api/processos/analise/sistemas", (IProcessAnalysisService svc) =>
        {
            try
            {
                return Results.Ok(svc.GetSystems());
            }
            catch (Exception ex)
            {
                return Results.Problem(
                    detail: ex.Message,
                    title: "process_analysis_error",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapGet("/api/processos/analise", (
            string? q,
            string? system,
            int? limit,
            IProcessAnalysisService svc) =>
        {
            try
            {
                var result = svc.Search(q, system, limit ?? 20);
                return Results.Ok(result);
            }
            catch (Exception ex)
            {
                return Results.Problem(
                    detail: ex.Message,
                    title: "process_analysis_error",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapGet("/api/processos/analise/item/{id}", (string id, IProcessAnalysisService svc) =>
        {
            try
            {
                var entry = svc.GetById(id);
                return entry is null ? Results.NotFound(new { message = "not_found" }) : Results.Ok(entry);
            }
            catch (Exception ex)
            {
                return Results.Problem(
                    detail: ex.Message,
                    title: "process_analysis_error",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();
    }
}
