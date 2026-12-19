using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using Dapper;
using Microsoft.Data.SqlClient;

namespace SendDoc.Api.Services;

/// <summary>
/// Arquivo separado com e-mail (Emails + Email_Arquivo) cruzado com Email_Envio
/// e, quando a fila já foi purgada, com Email_Envio_Historico Sent.
/// Enviado = o arquivo teve boleto enviado. Pendente = nenhum boleto saiu.
/// As quantidades de pendente e de erro ficam na linha, sem mudar o status do arquivo.
/// </summary>
public sealed class BoletoEmailArquivoQuery(IConfiguration cfg)
{
    public const int MaxDays = 150;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<DateTime, DayCache> _dias = new();
    private DateTime _minFilaLidoEm = DateTime.MinValue;
    private string _minFila = "";

    private sealed record DayCache(DateTime Utc, bool Fechado, List<BoletoEmailArquivoRow> Rows);

    public async Task<BoletoEmailArquivoResult> ListAsync(
        DateTime desde,
        DateTime ate,
        string? status,
        string? q,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        desde = desde.Date;
        ate = ate.Date;
        if (ate < desde)
            throw new ArgumentException("A data final é anterior à inicial.");
        if ((ate - desde).TotalDays > MaxDays)
            throw new ArgumentException($"O intervalo máximo é de {MaxDays} dias.");

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var statusNorm = NormalizeStatus(status);
        var termo = (q ?? "").Trim();

        var rows = await LoadRowsAsync(desde, ate, ct);

        IEnumerable<BoletoEmailArquivoRow> filtradas = rows.Where(r =>
            r.Vencimento.HasValue && r.Vencimento.Value.Date >= desde && r.Vencimento.Value.Date <= ate);
        if (statusNorm.Length > 0)
            filtradas = filtradas.Where(r => string.Equals(r.Status, statusNorm, StringComparison.OrdinalIgnoreCase));
        if (termo.Length > 0)
            filtradas = filtradas.Where(r => r.ArquivoNome.Contains(termo, StringComparison.OrdinalIgnoreCase));

        var lista = filtradas
            .OrderBy(r => r.Vencimento)
            .ThenBy(r => OrdemStatus(r.Status))
            .ThenBy(r => r.ArquivoNome, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var total = lista.Count;
        var pageItems = lista.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        return new BoletoEmailArquivoResult(
            desde,
            ate,
            total,
            page,
            pageSize,
            rows.Count,
            lista.Count(r => r.Status == "Enviado"),
            lista.Count(r => r.Status == "Pendente"),
            lista.Count(r => r.Erros > 0),
            lista.Sum(r => (long)r.Previstos),
            lista.Sum(r => (long)r.Enviados),
            lista.Sum(r => (long)r.Pendentes),
            lista.Sum(r => (long)r.Erros),
            pageItems);
    }

    private async Task<List<BoletoEmailArquivoRow>> LoadRowsAsync(DateTime desde, DateTime ate, CancellationToken ct)
    {
        var dias = new List<DateTime>();
        for (var dia = desde; dia <= ate; dia = dia.AddDays(1))
            dias.Add(dia);

        var hoje = DateTime.Today;
        var faltam = dias.Where(dia => !DiaAtual(dia, hoje)).ToList();
        if (faltam.Count > 0)
        {
            await _gate.WaitAsync(ct);
            try
            {
                faltam = dias.Where(dia => !DiaAtual(dia, hoje)).ToList();
                if (faltam.Count > 0)
                {
                    var minFila = await MinFilaAsync(ct);
                    var antigos = new List<DateTime>();
                    var vivos = new List<DateTime>();
                    foreach (var dia in faltam)
                    {
                        var dk = dia.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                        if (minFila.Length == 8 && string.CompareOrdinal(dk, minFila) <= 0)
                            antigos.Add(dia);
                        else
                            vivos.Add(dia);
                    }

                    foreach (var dia in antigos)
                        await CarregarDiaAsync(dia, true, ct);
                    if (vivos.Count > 0)
                        await CarregarIntervaloAsync(vivos.Min(), vivos.Max(), ct);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        var rows = new List<BoletoEmailArquivoRow>();
        foreach (var dia in dias)
        {
            if (_dias.TryGetValue(dia, out var cache))
                rows.AddRange(cache.Rows);
        }
        return rows;
    }

    private bool DiaAtual(DateTime dia, DateTime hoje)
    {
        if (!_dias.TryGetValue(dia, out var cache))
            return false;
        var idade = DateTime.UtcNow - cache.Utc;
        if (cache.Fechado && dia.Date < hoje)
            return idade < TimeSpan.FromHours(6);
        return idade < TimeSpan.FromMinutes(10);
    }

    private async Task<bool> CarregarDiaAsync(DateTime dia, bool usarHistorico, CancellationToken ct)
    {
        var cs = cfg.GetConnectionString("DefaultConnection")
                 ?? throw new InvalidOperationException("DefaultConnection ausente.");
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);

        var parametros = new DynamicParameters();
        parametros.Add("dia", dia.Date, DbType.Date);
        parametros.Add("dk", dia.ToString("yyyyMMdd", CultureInfo.InvariantCulture), DbType.AnsiStringFixedLength, size: 8);

        var rows = (await cn.QueryAsync<BoletoEmailArquivoRow>(new CommandDefinition(
            usarHistorico ? SqlDiaHistorico : SqlDia,
            parametros,
            commandTimeout: 90,
            cancellationToken: ct))).ToList();

        var fechado = true;
        foreach (var row in rows)
        {
            row.ArquivoNome ??= "";
            row.Vencimento = dia.Date;
            row.Status = Classificar(row);
            if (row.Pendentes > 0 || row.Erros > 0)
                fechado = false;
        }

        _dias[dia] = new DayCache(DateTime.UtcNow, fechado, rows);
        return fechado;
    }

    private async Task CarregarIntervaloAsync(DateTime desde, DateTime ate, CancellationToken ct)
    {
        var cs = cfg.GetConnectionString("DefaultConnection")
                 ?? throw new InvalidOperationException("DefaultConnection ausente.");
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);

        var parametros = new DynamicParameters();
        parametros.Add("ini", desde.Date, DbType.Date);
        parametros.Add("fim", ate.Date.AddDays(1), DbType.Date);

        var rows = (await cn.QueryAsync<BoletoEmailArquivoRow>(new CommandDefinition(
            SqlIntervalo,
            parametros,
            commandTimeout: 180,
            cancellationToken: ct))).ToList();

        var porDia = rows
            .Where(r => r.Vencimento.HasValue)
            .GroupBy(r => r.Vencimento!.Value.Date)
            .ToDictionary(g => g.Key, g => g.ToList());

        for (var dia = desde.Date; dia <= ate.Date; dia = dia.AddDays(1))
        {
            var lista = porDia.TryGetValue(dia, out var achou) ? achou : new List<BoletoEmailArquivoRow>();
            var fechado = true;
            foreach (var row in lista)
            {
                row.ArquivoNome ??= "";
                row.Vencimento = dia;
                row.Status = Classificar(row);
                if (row.Pendentes > 0 || row.Erros > 0)
                    fechado = false;
            }
            _dias[dia] = new DayCache(DateTime.UtcNow, fechado, lista);
        }
    }

    private async Task<string> MinFilaAsync(CancellationToken ct)
    {
        if (_minFila.Length > 0 && DateTime.UtcNow - _minFilaLidoEm < TimeSpan.FromMinutes(30))
            return _minFila;

        var cs = cfg.GetConnectionString("DefaultConnection")
                 ?? throw new InvalidOperationException("DefaultConnection ausente.");
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        var valor = await cn.ExecuteScalarAsync<string>(new CommandDefinition(
            "SELECT MIN(DateKey) FROM dbo.Email_Envio WITH (NOLOCK);",
            commandTimeout: 30,
            cancellationToken: ct));
        _minFila = (valor ?? "").Trim();
        _minFilaLidoEm = DateTime.UtcNow;
        return _minFila;
    }

    public static bool TryParseDate(string? raw, out DateTime data)
    {
        return DateTime.TryParseExact(
            (raw ?? "").Trim(),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out data);
    }

    public static (DateTime Desde, DateTime Ate) PeriodoPadrao(DateTime hoje)
    {
        var desde = new DateTime(hoje.Year, hoje.Month, 1);
        var ate = new DateTime(hoje.Year, hoje.Month, DateTime.DaysInMonth(hoje.Year, hoje.Month));
        return (desde, ate);
    }

    private static string NormalizeStatus(string? status)
    {
        var s = (status ?? "").Trim();
        if (s.Equals("Enviado", StringComparison.OrdinalIgnoreCase)) return "Enviado";
        if (s.Equals("Pendente", StringComparison.OrdinalIgnoreCase)) return "Pendente";
        return "";
    }

    private static string Classificar(BoletoEmailArquivoRow row)
    {
        return row.Enviados > 0 ? "Enviado" : "Pendente";
    }

    private static int OrdemStatus(string status) => status == "Pendente" ? 0 : 1;

    private const string SqlIntervalo = """
        SET NOCOUNT ON;
        SELECT
            ea.Arquivo_Id AS ArquivoId,
            ea.Arquivo_Nome AS ArquivoNome,
            CONVERT(date, e.dtVencimento) AS Vencimento,
            COUNT(*) AS Previstos,
            CAST(SUM(CASE WHEN ev.Status = 'Sent' OR ev10.Status = 'Sent' THEN 1 ELSE 0 END) AS int) AS Enviados,
            CAST(SUM(CASE
                WHEN COALESCE(ev.Status, '') <> 'Sent' AND COALESCE(ev10.Status, '') <> 'Sent'
                 AND COALESCE(ev.Status, '') <> 'Error' AND COALESCE(ev10.Status, '') <> 'Error'
                THEN 1 ELSE 0 END) AS int) AS Pendentes,
            CAST(SUM(CASE
                WHEN COALESCE(ev.Status, '') <> 'Sent' AND COALESCE(ev10.Status, '') <> 'Sent'
                 AND (ev.Status = 'Error' OR ev10.Status = 'Error')
                THEN 1 ELSE 0 END) AS int) AS Erros
        FROM dbo.Emails e WITH (NOLOCK)
        JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = e.Arquivo_id
        LEFT JOIN dbo.Email_Envio ev WITH (NOLOCK)
               ON ev.DateKey = CONVERT(char(8), e.dtVencimento, 112)
              AND ev.X_Id_Message = LTRIM(RTRIM(e.X_Id_Message))
        LEFT JOIN dbo.Email_Envio ev10 WITH (NOLOCK)
               ON LEN(LTRIM(RTRIM(e.X_Id_Message))) > 10
              AND ev10.DateKey = CONVERT(char(8), e.dtVencimento, 112)
              AND ev10.X_Id_Message = RIGHT(LTRIM(RTRIM(e.X_Id_Message)), 10)
        WHERE e.dtVencimento >= @ini AND e.dtVencimento < @fim
          AND e.X_Id_Message IS NOT NULL
          AND LTRIM(RTRIM(e.X_Id_Message)) <> ''
          AND ea.Arquivo_Nome NOT LIKE N'NT.%'
          AND ea.Arquivo_Nome NOT LIKE N'%CADASTRO%'
          AND ea.Arquivo_Nome NOT LIKE N'%ACOMP%'
          AND (
                ea.Arquivo_Nome LIKE N'%[_]EMAIL.TXT'
             OR ea.Arquivo_Nome LIKE N'I.FE%'
             OR ea.Arquivo_Nome LIKE N'%.FI.BI.%'
          )
        GROUP BY ea.Arquivo_Id, ea.Arquivo_Nome, CONVERT(date, e.dtVencimento);
        """;

    private const string SqlDia = """
        SET NOCOUNT ON;
        SELECT
            ea.Arquivo_Id AS ArquivoId,
            ea.Arquivo_Nome AS ArquivoNome,
            @dia AS Vencimento,
            COUNT(*) AS Previstos,
            SUM(CASE WHEN ev.Status = 'Sent' OR ev10.Status = 'Sent' THEN 1 ELSE 0 END) AS Enviados,
            SUM(CASE
                WHEN COALESCE(ev.Status, '') <> 'Sent' AND COALESCE(ev10.Status, '') <> 'Sent'
                 AND COALESCE(ev.Status, '') <> 'Error' AND COALESCE(ev10.Status, '') <> 'Error'
                THEN 1 ELSE 0 END) AS Pendentes,
            SUM(CASE
                WHEN COALESCE(ev.Status, '') <> 'Sent' AND COALESCE(ev10.Status, '') <> 'Sent'
                 AND (ev.Status = 'Error' OR ev10.Status = 'Error')
                THEN 1 ELSE 0 END) AS Erros
        FROM dbo.Emails e WITH (NOLOCK)
        JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = e.Arquivo_id
        LEFT JOIN dbo.Email_Envio ev WITH (NOLOCK)
               ON ev.DateKey = @dk AND ev.X_Id_Message = LTRIM(RTRIM(e.X_Id_Message))
        LEFT JOIN dbo.Email_Envio ev10 WITH (NOLOCK)
               ON LEN(LTRIM(RTRIM(e.X_Id_Message))) > 10
              AND ev10.DateKey = @dk
              AND ev10.X_Id_Message = RIGHT(LTRIM(RTRIM(e.X_Id_Message)), 10)
        WHERE e.dtVencimento >= @dia AND e.dtVencimento < DATEADD(day, 1, @dia)
          AND e.X_Id_Message IS NOT NULL
          AND LTRIM(RTRIM(e.X_Id_Message)) <> ''
          AND ea.Arquivo_Nome NOT LIKE N'NT.%'
          AND ea.Arquivo_Nome NOT LIKE N'%CADASTRO%'
          AND ea.Arquivo_Nome NOT LIKE N'%ACOMP%'
          AND (
                ea.Arquivo_Nome LIKE N'%[_]EMAIL.TXT'
             OR ea.Arquivo_Nome LIKE N'I.FE%'
             OR ea.Arquivo_Nome LIKE N'%.FI.BI.%'
          )
        GROUP BY ea.Arquivo_Id, ea.Arquivo_Nome;
        """;

    private const string SqlDiaHistorico = """
        SET NOCOUNT ON;
        SELECT
            ea.Arquivo_Id AS ArquivoId,
            ea.Arquivo_Nome AS ArquivoNome,
            @dia AS Vencimento,
            COUNT(*) AS Previstos,
            SUM(CASE
                WHEN ev.Status = 'Sent' OR ev10.Status = 'Sent'
                  OR h.X_Id_Message IS NOT NULL OR h10.X_Id_Message IS NOT NULL
                THEN 1 ELSE 0 END) AS Enviados,
            SUM(CASE
                WHEN COALESCE(ev.Status, '') <> 'Sent' AND COALESCE(ev10.Status, '') <> 'Sent'
                 AND h.X_Id_Message IS NULL AND h10.X_Id_Message IS NULL
                 AND COALESCE(ev.Status, '') <> 'Error' AND COALESCE(ev10.Status, '') <> 'Error'
                THEN 1 ELSE 0 END) AS Pendentes,
            SUM(CASE
                WHEN COALESCE(ev.Status, '') <> 'Sent' AND COALESCE(ev10.Status, '') <> 'Sent'
                 AND h.X_Id_Message IS NULL AND h10.X_Id_Message IS NULL
                 AND (ev.Status = 'Error' OR ev10.Status = 'Error')
                THEN 1 ELSE 0 END) AS Erros
        FROM dbo.Emails e WITH (NOLOCK)
        JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = e.Arquivo_id
        LEFT JOIN dbo.Email_Envio ev WITH (NOLOCK)
               ON ev.DateKey = @dk AND ev.X_Id_Message = LTRIM(RTRIM(e.X_Id_Message))
        LEFT JOIN dbo.Email_Envio ev10 WITH (NOLOCK)
               ON LEN(LTRIM(RTRIM(e.X_Id_Message))) > 10
              AND ev10.DateKey = @dk
              AND ev10.X_Id_Message = RIGHT(LTRIM(RTRIM(e.X_Id_Message)), 10)
        OUTER APPLY (
            SELECT TOP (1) h.X_Id_Message
              FROM dbo.Email_Envio_Historico h WITH (NOLOCK)
             WHERE h.Status = 'Sent' AND h.DateKey = @dk
               AND h.X_Id_Message = LTRIM(RTRIM(e.X_Id_Message))
        ) h
        OUTER APPLY (
            SELECT TOP (1) h10.X_Id_Message
              FROM dbo.Email_Envio_Historico h10 WITH (NOLOCK)
             WHERE h10.Status = 'Sent' AND h10.DateKey = @dk
               AND LEN(LTRIM(RTRIM(e.X_Id_Message))) > 10
               AND h10.X_Id_Message = RIGHT(LTRIM(RTRIM(e.X_Id_Message)), 10)
        ) h10
        WHERE e.dtVencimento >= @dia AND e.dtVencimento < DATEADD(day, 1, @dia)
          AND e.X_Id_Message IS NOT NULL
          AND LTRIM(RTRIM(e.X_Id_Message)) <> ''
          AND ea.Arquivo_Nome NOT LIKE N'NT.%'
          AND ea.Arquivo_Nome NOT LIKE N'%CADASTRO%'
          AND ea.Arquivo_Nome NOT LIKE N'%ACOMP%'
          AND (
                ea.Arquivo_Nome LIKE N'%[_]EMAIL.TXT'
             OR ea.Arquivo_Nome LIKE N'I.FE%'
             OR ea.Arquivo_Nome LIKE N'%.FI.BI.%'
          )
        GROUP BY ea.Arquivo_Id, ea.Arquivo_Nome;
        """;

}

public sealed class BoletoEmailArquivoRow
{
    public int ArquivoId { get; set; }
    public string ArquivoNome { get; set; } = "";
    public DateTime? Vencimento { get; set; }
    public int Previstos { get; set; }
    public int Enviados { get; set; }
    public int Pendentes { get; set; }
    public int Erros { get; set; }
    public string Status { get; set; } = "";
}

public sealed record BoletoEmailArquivoResult(
    DateTime Desde,
    DateTime Ate,
    int Total,
    int Page,
    int PageSize,
    int ArquivosNaJanela,
    int ArquivosEnviados,
    int ArquivosPendentes,
    int ArquivosProblema,
    long BoletosPrevistos,
    long BoletosEnviados,
    long BoletosPendentes,
    long BoletosErros,
    IReadOnlyList<BoletoEmailArquivoRow> Items);
