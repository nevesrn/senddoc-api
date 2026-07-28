using Microsoft.Data.SqlClient;
using SendDoc.Api.Services.ProcessAnalysis;
using SendDoc.Api.Services.RecuperaDev;

namespace SendDoc.Api;

public static class RecuperaDevEndpoints
{
    public static void MapRecuperaDevEndpoints(this WebApplication app)
    {
        app.MapPost("/api/recupera/pedidos/novo-processo", async (
            HttpContext ctx,
            IRecuperaDevService svc,
            CancellationToken ct) =>
        {
            if (!RecuperaDevAccess.IsAdmin(ctx.User))
                return Results.Forbid();

            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { message = "multipart_required" });

            var form = await ctx.Request.ReadFormAsync(ct);
            var processName = form["processName"].ToString();
            var generationMode = form["generationMode"].ToString();
            var description = form["description"].ToString();
            var baseProcessName = form["baseProcessName"].ToString();
            var layoutFile = form.Files.GetFile("layoutFile");
            var sampleFile = form.Files.GetFile("sampleFile");

            if (string.IsNullOrWhiteSpace(processName))
                return Results.BadRequest(new { message = "processName_required" });

            if (string.IsNullOrWhiteSpace(generationMode))
                generationMode = RecuperaGenerationModes.AutoLayout;

            var isManual = generationMode.Equals(RecuperaGenerationModes.Manual, StringComparison.OrdinalIgnoreCase);
            var isDuplicate = generationMode.Equals(RecuperaGenerationModes.Duplicar, StringComparison.OrdinalIgnoreCase);
            var isAssistido = generationMode.Equals(RecuperaGenerationModes.AssistidoIA, StringComparison.OrdinalIgnoreCase);
            var isAlterar = generationMode.Equals(RecuperaGenerationModes.Alterar, StringComparison.OrdinalIgnoreCase);
            var isAuto = !isManual && !isDuplicate && !isAssistido && !isAlterar;

            if (isAuto)
            {
                if (layoutFile is null || layoutFile.Length == 0)
                    return Results.BadRequest(new { message = "layoutFile_required" });
                if (sampleFile is null || sampleFile.Length == 0)
                    return Results.BadRequest(new { message = "sampleFile_required" });
            }

            byte[]? layoutBytes = null;
            byte[]? sampleBytes = null;
            if (layoutFile is { Length: > 0 })
            {
                await using var layoutStream = layoutFile.OpenReadStream();
                using var layoutMs = new MemoryStream();
                await layoutStream.CopyToAsync(layoutMs, ct);
                layoutBytes = layoutMs.ToArray();
            }
            if (sampleFile is { Length: > 0 })
            {
                await using var sampleStream = sampleFile.OpenReadStream();
                using var sampleMs = new MemoryStream();
                await sampleStream.CopyToAsync(sampleMs, ct);
                sampleBytes = sampleMs.ToArray();
            }

            try
            {
                var created = await svc.CreateNovoProcessoAsync(
                    RecuperaDevAccess.GetUserEmail(ctx.User),
                    generationMode,
                    processName,
                    string.IsNullOrWhiteSpace(description) ? null : description,
                    string.IsNullOrWhiteSpace(baseProcessName) ? null : baseProcessName,
                    layoutFile?.FileName,
                    layoutBytes,
                    sampleFile?.FileName,
                    sampleBytes,
                    ct);
                return Results.Ok(created);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (SqlException ex) when (ex.Number is 208 or 4060)
            {
                return Results.Problem(
                    detail: "Execute sql/2026-06-25_create_recupera_change_request.sql no banco.",
                    title: "database_error",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapGet("/api/recupera/pedidos", async (
            HttpContext ctx,
            IRecuperaDevService svc,
            CancellationToken ct) =>
        {
            if (!RecuperaDevAccess.IsAdmin(ctx.User))
                return Results.Forbid();

            var list = await svc.ListAsync(null, ct);
            return Results.Ok(list);
        }).RequireAuthorization();

        app.MapGet("/api/recupera/pedidos/{requestId:guid}", async (
            Guid requestId,
            HttpContext ctx,
            IRecuperaDevService svc,
            CancellationToken ct) =>
        {
            if (!RecuperaDevAccess.IsAdmin(ctx.User))
                return Results.Forbid();

            var detail = await svc.GetAsync(requestId, ct);
            return detail is null ? Results.NotFound(new { message = "not_found" }) : Results.Ok(detail);
        }).RequireAuthorization();

        app.MapPost("/api/recupera/pedidos/{requestId:guid}/mensagem", async (
            Guid requestId,
            HttpContext ctx,
            IRecuperaDevService svc,
            RecuperaMessageRequest body,
            CancellationToken ct) =>
        {
            if (!RecuperaDevAccess.IsAdmin(ctx.User))
                return Results.Forbid();
            if (string.IsNullOrWhiteSpace(body.Body))
                return Results.BadRequest(new { message = "body_required" });

            var detail = await svc.GetAsync(requestId, ct);
            if (detail is null)
                return Results.NotFound(new { message = "not_found" });

            await svc.AddMessageAsync(requestId, RecuperaDevAccess.GetUserEmail(ctx.User), body.Body.Trim(), false, ct);
            return Results.Ok(new { ok = true });
        }).RequireAuthorization();

        app.MapPost("/api/recupera/pedidos/{requestId:guid}/publicar-build", async (
            Guid requestId,
            HttpContext ctx,
            IRecuperaDevService svc,
            CancellationToken ct) =>
        {
            if (!RecuperaDevAccess.IsAdmin(ctx.User))
                return Results.Forbid();

            try
            {
                var ok = await svc.RequestPublishBuildAsync(requestId, RecuperaDevAccess.GetUserEmail(ctx.User), ct);
                return ok ? Results.Ok(new { ok = true }) : Results.NotFound(new { message = "not_found" });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapPost("/api/recupera/pedidos/{requestId:guid}/aprovar-deploy", async (
            Guid requestId,
            HttpContext ctx,
            IRecuperaDevService svc,
            CancellationToken ct) =>
        {
            if (!RecuperaDevAccess.IsAdmin(ctx.User))
                return Results.Forbid();

            try
            {
                var ok = await svc.ApproveDeployAsync(requestId, RecuperaDevAccess.GetUserEmail(ctx.User), ct);
                return ok ? Results.Ok(new { ok = true }) : Results.NotFound(new { message = "not_found" });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapPost("/api/recupera/pedidos/{requestId:guid}/retry-deploy", async (
            Guid requestId,
            HttpContext ctx,
            IRecuperaDevService svc,
            CancellationToken ct) =>
        {
            if (!RecuperaDevAccess.IsAdmin(ctx.User))
                return Results.Forbid();

            try
            {
                var ok = await svc.RetryDeployAsync(requestId, RecuperaDevAccess.GetUserEmail(ctx.User), ct);
                return ok ? Results.Ok(new { ok = true }) : Results.NotFound(new { message = "not_found" });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapGet("/api/recupera/pedidos/{requestId:guid}/verificar-deploy", async (
            Guid requestId,
            HttpContext ctx,
            IRecuperaDevService svc,
            CancellationToken ct) =>
        {
            if (!RecuperaDevAccess.IsAdmin(ctx.User))
                return Results.Forbid();

            try
            {
                var status = await svc.VerifyDeployAsync(requestId, ct);
                return Results.Ok(status);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapPost("/api/recupera/pedidos/{requestId:guid}/sincronizar-115", async (
            Guid requestId,
            HttpContext ctx,
            IRecuperaDevService svc,
            CancellationToken ct) =>
        {
            if (!RecuperaDevAccess.IsAdmin(ctx.User))
                return Results.Forbid();

            try
            {
                var result = await svc.SyncDeployIfNeededAsync(requestId, RecuperaDevAccess.GetUserEmail(ctx.User), ct);
                return Results.Ok(result);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapPost("/api/recupera/pedidos/{requestId:guid}/atualizar-layout", async (
            Guid requestId,
            HttpContext ctx,
            IRecuperaDevService svc,
            CancellationToken ct) =>
        {
            if (!RecuperaDevAccess.IsAdmin(ctx.User))
                return Results.Forbid();

            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { message = "multipart_required" });

            var form = await ctx.Request.ReadFormAsync(ct);
            var layoutFile = form.Files.GetFile("layoutFile");
            var sampleFile = form.Files.GetFile("sampleFile");

            if (layoutFile is null || layoutFile.Length == 0)
                return Results.BadRequest(new { message = "layoutFile_required" });

            byte[] layoutBytes;
            await using (var layoutStream = layoutFile.OpenReadStream())
            using (var layoutMs = new MemoryStream())
            {
                await layoutStream.CopyToAsync(layoutMs, ct);
                layoutBytes = layoutMs.ToArray();
            }

            byte[]? sampleBytes = null;
            if (sampleFile is { Length: > 0 })
            {
                await using var sampleStream = sampleFile.OpenReadStream();
                using var sampleMs = new MemoryStream();
                await sampleStream.CopyToAsync(sampleMs, ct);
                sampleBytes = sampleMs.ToArray();
            }

            try
            {
                var ok = await svc.UpdateLayoutAndRetryAsync(
                    requestId,
                    RecuperaDevAccess.GetUserEmail(ctx.User),
                    layoutFile.FileName,
                    layoutBytes,
                    sampleFile?.FileName,
                    sampleBytes,
                    ct);
                return ok ? Results.Ok(new { ok = true }) : Results.NotFound(new { message = "not_found" });
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapPost("/api/recupera/pedidos/{requestId:guid}/reprocessar", async (
            Guid requestId,
            HttpContext ctx,
            IRecuperaDevService svc,
            CancellationToken ct) =>
        {
            if (!RecuperaDevAccess.IsAdmin(ctx.User))
                return Results.Forbid();

            try
            {
                var ok = await svc.RetryBuildAsync(requestId, RecuperaDevAccess.GetUserEmail(ctx.User), ct);
                return ok ? Results.Ok(new { ok = true }) : Results.NotFound(new { message = "not_found" });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapPost("/api/recupera/pedidos/{requestId:guid}/limpar-historico", async (
            Guid requestId,
            HttpContext ctx,
            IRecuperaDevService svc,
            CancellationToken ct) =>
        {
            if (!RecuperaDevAccess.IsAdmin(ctx.User))
                return Results.Forbid();

            try
            {
                var ok = await svc.ClearHistoryAsync(requestId, RecuperaDevAccess.GetUserEmail(ctx.User), ct);
                return ok ? Results.Ok(new { ok = true }) : Results.NotFound(new { message = "not_found" });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }
        }).RequireAuthorization();

        app.MapGet("/api/recupera/worker/next", async (
            HttpContext ctx,
            IConfiguration cfg,
            IRecuperaDevService svc,
            CancellationToken ct) =>
        {
            if (!ValidateWorkerKey(ctx, cfg))
                return Results.Unauthorized();

            var job = await svc.ClaimNextJobAsync(ct);
            return job is null ? Results.NoContent() : Results.Ok(job);
        });

        app.MapPost("/api/recupera/worker/sync-catalog", async (
            HttpContext ctx,
            IConfiguration cfg,
            IRecuperaProcessCatalogStore catalogStore,
            IProcessAnalysisService analysisService,
            RecuperaCatalogSyncRequest body,
            CancellationToken ct) =>
        {
            if (!ValidateWorkerKey(ctx, cfg))
                return Results.Unauthorized();

            if (body.Items is null || body.Items.Count == 0)
                return Results.BadRequest(new { message = "items_required" });

            try
            {
                var syncedBy = string.IsNullOrWhiteSpace(body.SyncedBy) ? "worker" : body.SyncedBy.Trim();
                var count = await catalogStore.ReplaceAllAsync(body.Items, syncedBy, ct);
                analysisService.InvalidateRecuperaCache();
                return Results.Ok(new { ok = true, count });
            }
            catch (SqlException ex) when (ex.Number is 208 or 4060)
            {
                return Results.Problem(
                    detail: "Execute sql/2026-06-27_create_recupera_process_catalog.sql no banco.",
                    title: "database_error",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        app.MapPost("/api/recupera/worker/{requestId:guid}/status", async (
            Guid requestId,
            HttpContext ctx,
            IConfiguration cfg,
            IRecuperaDevService svc,
            RecuperaWorkerStatusUpdate body,
            CancellationToken ct) =>
        {
            if (!ValidateWorkerKey(ctx, cfg))
                return Results.Unauthorized();

            if (string.IsNullOrWhiteSpace(body.Status))
                return Results.BadRequest(new { message = "status_required" });

            await svc.UpdateWorkerStatusAsync(requestId, body, ct);
            return Results.Ok(new { ok = true });
        });

        app.MapGet("/api/recupera/processos/analise", (
            HttpContext ctx,
            string? q,
            int? limit,
            IProcessAnalysisService svc) =>
        {
            if (!RecuperaDevAccess.IsAdmin(ctx.User))
                return Results.Forbid();

            try
            {
                return Results.Ok(svc.SearchRecupera(q, limit ?? 25));
            }
            catch (Exception ex)
            {
                return Results.Problem(
                    detail: ex.Message,
                    title: "recupera_process_analysis_error",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapGet("/api/recupera/processos/analise/resumo", async (
            HttpContext ctx,
            IProcessAnalysisService svc,
            CancellationToken ct) =>
        {
            if (!RecuperaDevAccess.IsAdmin(ctx.User))
                return Results.Forbid();

            try
            {
                var meta = await svc.GetRecuperaCatalogMetaAsync(ct);
                return Results.Ok(new
                {
                    system = "Recupera",
                    count = svc.GetRecuperaCount(),
                    source = meta is not null ? "database" : "filesystem",
                    lastSyncUtc = meta?.LastSyncUtc,
                    syncedBy = meta?.SyncedBy
                });
            }
            catch (Exception ex)
            {
                return Results.Problem(
                    detail: ex.Message,
                    title: "recupera_process_analysis_error",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapGet("/api/recupera/processos/analise/alter-preview", (
            HttpContext ctx,
            string id,
            IProcessAnalysisService svc) =>
        {
            if (!RecuperaDevAccess.IsAdmin(ctx.User))
                return Results.Forbid();

            if (string.IsNullOrWhiteSpace(id))
                return Results.BadRequest(new { message = "id_required" });

            try
            {
                var preview = svc.BuildRecuperaAlterContext(id);
                return preview is null
                    ? Results.NotFound(new { message = "not_found" })
                    : Results.Ok(preview);
            }
            catch (Exception ex)
            {
                return Results.Problem(
                    detail: ex.Message,
                    title: "recupera_alter_preview_error",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapGet("/api/recupera/processos/analise/item/{id}", (
            HttpContext ctx,
            string id,
            IProcessAnalysisService svc) =>
        {
            if (!RecuperaDevAccess.IsAdmin(ctx.User))
                return Results.Forbid();

            try
            {
                var entry = svc.GetRecuperaById(id);
                return entry is null ? Results.NotFound(new { message = "not_found" }) : Results.Ok(entry);
            }
            catch (Exception ex)
            {
                return Results.Problem(
                    detail: ex.Message,
                    title: "recupera_process_analysis_error",
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();
    }

    private static bool ValidateWorkerKey(HttpContext ctx, IConfiguration cfg)
    {
        var expected = cfg["RecuperaDev:WorkerApiKey"];
        if (string.IsNullOrWhiteSpace(expected))
            return false;

        if (!ctx.Request.Headers.TryGetValue("X-Recupera-Worker-Key", out var provided))
            return false;

        return string.Equals(provided.ToString(), expected, StringComparison.Ordinal);
    }

    private sealed record RecuperaMessageRequest(string Body);
}
