using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;

namespace SendDoc.Api.Services;

/// <summary>
/// Cruza Emails x Email_Envio. Nao grava tabela de historico:
/// se o Email_Envio existir, o furo some da consulta.
/// </summary>
public sealed class BoletoFuroQuery(IConfiguration cfg)
{
    public const int DefaultDaysBefore = 8;
    public static readonly DateTime DefaultStartDate = new(2026, 9, 1);

    public async Task<BoletoFuroResult> ListAsync(
        DateTime? startDate,
        int? daysBefore,
        int page,
        int pageSize,
        CancellationToken ct)
    {
        var ini = (startDate ?? DefaultStartDate).Date;
        var days = daysBefore is > 0 ? daysBefore.Value : DefaultDaysBefore;
        var hoje = DateTime.Today;
        var vencAte = hoje.AddDays(days);
        var fimExcl = vencAte.AddDays(1);
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);

        var cs = cfg.GetConnectionString("DefaultConnection")
                 ?? throw new InvalidOperationException("DefaultConnection ausente.");

        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);

        await using (var drop = new SqlCommand("IF OBJECT_ID('tempdb..#em') IS NOT NULL DROP TABLE #em;", cn))
            await drop.ExecuteNonQueryAsync(ct);

        await using (var create = new SqlCommand("""
            CREATE TABLE #em (
                xid varchar(20) COLLATE database_default NOT NULL,
                dtEnvio datetime NULL,
                dtVencimento datetime NULL,
                StatusEnvio int NULL,
                Arquivo_id int NULL,
                DateKeyVenc char(8) NOT NULL,
                DateKeyEnvio char(8) NULL
            );
            """, cn))
            await create.ExecuteNonQueryAsync(ct);

        await using (var ins = new SqlCommand("""
            INSERT INTO #em (xid, dtEnvio, dtVencimento, StatusEnvio, Arquivo_id, DateKeyVenc, DateKeyEnvio)
            SELECT
                LTRIM(RTRIM(e.X_Id_Message)),
                e.dtEnvio,
                e.dtVencimento,
                e.StatusEnvio,
                e.Arquivo_id,
                CONVERT(char(8), e.dtVencimento, 112),
                CONVERT(char(8), e.dtEnvio, 112)
              FROM dbo.Emails e WITH (NOLOCK)
             WHERE e.dtVencimento >= @ini AND e.dtVencimento < @fim
               AND e.X_Id_Message IS NOT NULL
               AND LTRIM(RTRIM(e.X_Id_Message)) <> '';
            CREATE CLUSTERED INDEX IX_em ON #em (DateKeyVenc, xid);
            """, cn) { CommandTimeout = 180 })
        {
            ins.Parameters.AddWithValue("@ini", ini);
            ins.Parameters.AddWithValue("@fim", fimExcl);
            await ins.ExecuteNonQueryAsync(ct);
        }

        const string filtroArquivo = """
            AND ea.Arquivo_Nome LIKE N'%[_]EMAIL.TXT'
            AND ea.Arquivo_Nome NOT LIKE N'NT.%'
            """;

        var total = await cn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*)
              FROM #em e
              LEFT JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = e.Arquivo_id
              LEFT JOIN dbo.Email_Envio ev WITH (NOLOCK)
                     ON ev.DateKey = e.DateKeyVenc AND ev.X_Id_Message = e.xid
              LEFT JOIN dbo.Email_Envio ev2 WITH (NOLOCK)
                     ON ev2.DateKey = e.DateKeyEnvio AND ev2.X_Id_Message = e.xid AND ev.X_Id_Message IS NULL
             WHERE ev.X_Id_Message IS NULL AND ev2.X_Id_Message IS NULL
            """ + filtroArquivo, commandTimeout: 180, cancellationToken: ct));

        var offset = (page - 1) * pageSize;
        var items = (await cn.QueryAsync<BoletoFuroItem>(new CommandDefinition("""
            SELECT
                e.xid AS XId,
                e.dtEnvio AS DtEnvio,
                e.dtVencimento AS DtVencimento,
                e.StatusEnvio,
                e.Arquivo_id AS ArquivoId,
                LTRIM(RTRIM(ISNULL(ea.Arquivo_Nome,''))) AS ArquivoNome,
                e.DateKeyVenc
              FROM #em e
              LEFT JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = e.Arquivo_id
              LEFT JOIN dbo.Email_Envio ev WITH (NOLOCK)
                     ON ev.DateKey = e.DateKeyVenc AND ev.X_Id_Message = e.xid
              LEFT JOIN dbo.Email_Envio ev2 WITH (NOLOCK)
                     ON ev2.DateKey = e.DateKeyEnvio AND ev2.X_Id_Message = e.xid AND ev.X_Id_Message IS NULL
             WHERE ev.X_Id_Message IS NULL AND ev2.X_Id_Message IS NULL
            """ + filtroArquivo + """
             ORDER BY e.dtVencimento, e.Arquivo_id, e.xid
             OFFSET @off ROWS FETCH NEXT @ps ROWS ONLY
            """, new { off = offset, ps = pageSize }, commandTimeout: 180, cancellationToken: ct))).ToList();

        var porArquivo = (await cn.QueryAsync<BoletoFuroArquivo>(new CommandDefinition("""
            SELECT
                e.Arquivo_id AS ArquivoId,
                LTRIM(RTRIM(ISNULL(ea.Arquivo_Nome,''))) AS ArquivoNome,
                COUNT(*) AS Qtd
              FROM #em e
              LEFT JOIN dbo.Email_Arquivo ea WITH (NOLOCK) ON ea.Arquivo_Id = e.Arquivo_id
              LEFT JOIN dbo.Email_Envio ev WITH (NOLOCK)
                     ON ev.DateKey = e.DateKeyVenc AND ev.X_Id_Message = e.xid
              LEFT JOIN dbo.Email_Envio ev2 WITH (NOLOCK)
                     ON ev2.DateKey = e.DateKeyEnvio AND ev2.X_Id_Message = e.xid AND ev.X_Id_Message IS NULL
             WHERE ev.X_Id_Message IS NULL AND ev2.X_Id_Message IS NULL
            """ + filtroArquivo + """
             GROUP BY e.Arquivo_id, ea.Arquivo_Nome
             ORDER BY COUNT(*) DESC
            """, commandTimeout: 180, cancellationToken: ct))).ToList();

        return new BoletoFuroResult(
            ini,
            vencAte,
            days,
            hoje.AddDays(days),
            total,
            page,
            pageSize,
            items,
            porArquivo);
    }
}

public sealed record BoletoFuroResult(
    DateTime StartDate,
    DateTime VencimentoAte,
    int DaysBefore,
    DateTime AlvoD8,
    int Total,
    int Page,
    int PageSize,
    IReadOnlyList<BoletoFuroItem> Items,
    IReadOnlyList<BoletoFuroArquivo> PorArquivo);

public sealed record BoletoFuroItem(
    string XId,
    DateTime? DtEnvio,
    DateTime? DtVencimento,
    int? StatusEnvio,
    int? ArquivoId,
    string ArquivoNome,
    string DateKeyVenc);

public sealed record BoletoFuroArquivo(int? ArquivoId, string ArquivoNome, int Qtd);
