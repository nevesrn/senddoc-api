using Dapper;
using Microsoft.Data.SqlClient;
using SendDoc.Api.Services;

namespace SendDoc.Api.Services.Telegramas;

public sealed class TelegramaCertificateService
{
    private readonly IConfiguration _cfg;
    private readonly IAzureBlobService _blob;
    private readonly ICertificateComunicadoNovoService _certSvc;

    public TelegramaCertificateService(
        IConfiguration cfg,
        IAzureBlobService blob,
        ICertificateComunicadoNovoService certSvc)
    {
        _cfg = cfg;
        _blob = blob;
        _certSvc = certSvc;
    }

    public async Task<IResult> GenerateAsync(string file, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(file))
            return Results.BadRequest(new { message = "file_invalido" });

        var stem = CertificateStoragePaths.NormalizeTelegramaJsonStem(file);
        var candidates = CertificateStoragePaths.BuildTelegramaJsonCandidates(file, _cfg);

        await using var cn = new SqlConnection(_cfg.GetConnectionString("DefaultConnection"));
        var joinPath = await cn.ExecuteScalarAsync<string?>(new CommandDefinition(@"
SELECT TOP 1 JoinPath
FROM dbo.Telegrama_Registro WITH (NOLOCK)
WHERE Codigo = @Codigo;",
            new { Codigo = stem },
            cancellationToken: ct));
        if (!string.IsNullOrWhiteSpace(joinPath))
            candidates.Insert(0, joinPath.Replace('\\', '/').TrimStart('/'));

        byte[]? jsonBytes = null;
        string? foundPath = null;
        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            await using var stream = await _blob.TryDownloadAsync(candidate, ct);
            if (stream is null)
                continue;
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, ct);
            jsonBytes = ms.ToArray();
            foundPath = candidate;
            break;
        }

        if (jsonBytes is null || foundPath is null)
        {
            return Results.NotFound(new
            {
                message = "Arquivo JSON nao encontrado no storage.",
                file,
                stem,
                candidates
            });
        }

        await using var s = new MemoryStream(jsonBytes);
        var pdf = await _certSvc.TryGenerateAsync(s, ct);
        if (pdf is null)
            return Results.Problem("Falha ao gerar PDF do certificado.", statusCode: 500);

        var fileName = $"{stem}_{DateTime.UtcNow:yyyyMMddHHmmss}.pdf";
        return Results.File(pdf, "application/pdf", fileName);
    }
}
