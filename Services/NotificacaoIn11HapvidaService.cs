using System.Globalization;
using Dapper;
using Microsoft.Data.SqlClient;
using SendDoc.Api.Services.HapvidaBoletos;

namespace SendDoc.Api.Services;

public sealed class NotificacaoIn11HapvidaOptions
{
    public const string SectionName = "NotificacaoIn11Hapvida";

    /// <summary>5 = enviado por carta (ClSFormat / Hapvida). IN11 sempre carta.</summary>
    public int CdEvento { get; set; } = 5;
    public int PollSeconds { get; set; } = 60;
    public int BatchSize { get; set; } = 100;
    public int MaxAttempts { get; set; } = 5;
    public int MinIntervalMs { get; set; } = 500;
    public bool Enabled { get; set; } = true;
}

public interface INotificacaoIn11HapvidaService
{
    Task<int> EnqueueAsync(
        IEnumerable<string> xIdMessages,
        int? arquivoId,
        long? batchId,
        string source,
        CancellationToken ct = default);

    Task<(int Processed, int Sent, int Errors)> ProcessPendingAsync(CancellationToken ct = default);
}

public sealed class NotificacaoIn11HapvidaService : INotificacaoIn11HapvidaService
{
    private readonly IConfiguration _cfg;
    private readonly IHapvidaGraficaClient _hapvida;
    private readonly NotificacaoIn11HapvidaOptions _opt;
    private readonly ILogger<NotificacaoIn11HapvidaService> _log;
    private readonly SemaphoreSlim _sendThrottle = new(1, 1);
    private DateTimeOffset _nextSendAtUtc = DateTimeOffset.MinValue;

    public NotificacaoIn11HapvidaService(
        IConfiguration cfg,
        IHapvidaGraficaClient hapvida,
        Microsoft.Extensions.Options.IOptions<NotificacaoIn11HapvidaOptions> options,
        ILogger<NotificacaoIn11HapvidaService> log)
    {
        _cfg = cfg;
        _hapvida = hapvida;
        _opt = options.Value;
        _log = log;
    }

    public static bool TryParseNuNotificacao(string? xIdMessage, out int nuNotificacao)
    {
        nuNotificacao = 0;
        var s = (xIdMessage ?? "").Trim();
        if (s.Length == 0)
            return false;

        if (s.StartsWith('N') || s.StartsWith('n'))
            s = s[1..];

        return int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out nuNotificacao)
               && nuNotificacao > 0;
    }

    public async Task<int> EnqueueAsync(
        IEnumerable<string> xIdMessages,
        int? arquivoId,
        long? batchId,
        string source,
        CancellationToken ct = default)
    {
        var nuList = xIdMessages
            .Select(x => x?.Trim())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(x =>
            {
                TryParseNuNotificacao(x, out var nu);
                return nu;
            })
            .Where(nu => nu > 0)
            .Distinct()
            .ToList();

        if (nuList.Count == 0)
            return 0;

        var cs = _cfg.GetConnectionString("DefaultConnection")
                 ?? throw new InvalidOperationException("DefaultConnection ausente.");

        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);

        var inserted = 0;
        foreach (var nu in nuList)
        {
            inserted += await cn.ExecuteAsync(new CommandDefinition(@"
IF NOT EXISTS (SELECT 1 FROM dbo.Notificacao_In11_Hapvida_Evento WITH (UPDLOCK, HOLDLOCK) WHERE NuNotificacao = @nu)
BEGIN
    INSERT INTO dbo.Notificacao_In11_Hapvida_Evento (NuNotificacao, CdEvento, Arquivo_Id, BatchId, Source, Status)
    VALUES (@nu, @cdEvento, @arquivoId, @batchId, @source, N'Pending');
END",
                new { nu, cdEvento = _opt.CdEvento, arquivoId, batchId, source = source?.Trim() ?? "PortalIn11" },
                cancellationToken: ct));
        }

        return inserted;
    }

    public async Task<(int Processed, int Sent, int Errors)> ProcessPendingAsync(CancellationToken ct = default)
    {
        if (!_opt.Enabled)
            return (0, 0, 0);

        if (!_hapvida.IsConfigured)
        {
            _log.LogWarning("HapvidaGrafica nao configurada — fila IN11 Hapvida pausada.");
            return (0, 0, 0);
        }

        var cs = _cfg.GetConnectionString("DefaultConnection")
                 ?? throw new InvalidOperationException("DefaultConnection ausente.");

        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);

        var pending = (await cn.QueryAsync<(long Id, int NuNotificacao)>(new CommandDefinition(@"
SELECT TOP (@take) Id, NuNotificacao
FROM dbo.Notificacao_In11_Hapvida_Evento WITH (READPAST, UPDLOCK, ROWLOCK)
WHERE Status = N'Pending'
  AND Attempts < @maxAttempts
ORDER BY Id ASC;",
            new { take = Math.Max(1, _opt.BatchSize), maxAttempts = Math.Max(1, _opt.MaxAttempts) },
            cancellationToken: ct))).ToList();

        if (pending.Count == 0)
            return (0, 0, 0);

        var sent = 0;
        var errors = 0;

        foreach (var row in pending)
        {
            ct.ThrowIfCancellationRequested();
            await ThrottleAsync(ct);

            HapvidaIncluiNotificacaoResult result;
            try
            {
                result = await _hapvida.IncluiNotificacaoAsync(_opt.CdEvento, row.NuNotificacao, ct);
            }
            catch (Exception ex)
            {
                errors++;
                await cn.ExecuteAsync(@"
UPDATE dbo.Notificacao_In11_Hapvida_Evento
   SET Status = CASE WHEN Attempts + 1 >= @maxAttempts THEN N'Error' ELSE N'Pending' END,
       Attempts = Attempts + 1,
       HttpStatus = NULL,
       ResponseText = @msg
 WHERE Id = @id;",
                    new { id = row.Id, maxAttempts = _opt.MaxAttempts, msg = Truncate(ex.Message, 3900) });
                _log.LogWarning(ex, "IN11 Hapvida falhou nu={Nu}", row.NuNotificacao);
                continue;
            }

            if (result.IsSuccess)
            {
                sent++;
                await cn.ExecuteAsync(@"
UPDATE dbo.Notificacao_In11_Hapvida_Evento
   SET Status = N'Sent',
       Attempts = Attempts + 1,
       HttpStatus = @http,
       ResponseText = @resp,
       SentAt = SYSUTCDATETIME()
 WHERE Id = @id;",
                    new { id = row.Id, http = result.HttpStatus, resp = Truncate(result.Raw, 3900) });
            }
            else
            {
                errors++;
                await cn.ExecuteAsync(@"
UPDATE dbo.Notificacao_In11_Hapvida_Evento
   SET Status = CASE WHEN Attempts + 1 >= @maxAttempts THEN N'Error' ELSE N'Pending' END,
       Attempts = Attempts + 1,
       HttpStatus = @http,
       ResponseText = @resp
 WHERE Id = @id;",
                    new
                    {
                        id = row.Id,
                        maxAttempts = _opt.MaxAttempts,
                        http = result.HttpStatus,
                        resp = Truncate(result.Raw ?? result.Mensagem, 3900)
                    });
                _log.LogWarning("IN11 Hapvida HTTP {Http} nu={Nu} resp={Resp}",
                    result.HttpStatus, row.NuNotificacao, Truncate(result.Raw ?? result.Mensagem, 200));
            }
        }

        return (pending.Count, sent, errors);
    }

    private async Task ThrottleAsync(CancellationToken ct)
    {
        var wait = _nextSendAtUtc - DateTimeOffset.UtcNow;
        if (wait > TimeSpan.Zero)
            await Task.Delay(wait, ct);

        await _sendThrottle.WaitAsync(ct);
        try
        {
            wait = _nextSendAtUtc - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);

            _nextSendAtUtc = DateTimeOffset.UtcNow.AddMilliseconds(Math.Max(0, _opt.MinIntervalMs));
        }
        finally
        {
            _sendThrottle.Release();
        }
    }

    private static string Truncate(string? s, int max)
        => string.IsNullOrEmpty(s) || s.Length <= max ? s ?? "" : s[..max];
}
