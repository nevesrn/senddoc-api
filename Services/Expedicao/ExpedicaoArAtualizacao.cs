using Dapper;
using Microsoft.Data.SqlClient;

namespace SendDoc.Api.Services.Expedicao;

public sealed class ExpedicaoArLoteResultado
{
    public int Consultados { get; init; }
    public int ComImagem { get; init; }
    public int Pendentes { get; init; }
}

public static class ExpedicaoArAtualizacao
{
    private const string Tabela = "dbo.ExpedicaoBoletoAcomp";
    private const int Lote = 40;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<ExpedicaoArLoteResultado> ExecutarAsync(
        IConfiguration cfg,
        string? q,
        CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            return await ExecutarDentroAsync(cfg, q, ct);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<ExpedicaoArLoteResultado> ExecutarDentroAsync(
        IConfiguration cfg,
        string? q,
        CancellationToken ct)
    {
        var cs = cfg.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(cs))
            throw new InvalidOperationException("DefaultConnection nao configurada.");

        await using var conn = new SqlConnection(cs);
        await GarantirColunasAsync(conn, ct);

        var horasSemBaixa = cfg.GetValue("CorreiosSgd:IntervaloSemBaixaHoras", 6);
        if (horasSemBaixa < 1)
            horasSemBaixa = 6;

        var param = new DynamicParameters();
        param.Add("horasSemBaixa", horasSemBaixa);
        var filtros = new List<string>
        {
            "NULLIF(LTRIM(RTRIM(FaixaRegistro)), '') IS NOT NULL",
            """
            (
                StatusAr IS NULL
                OR (
                    StatusAr IN (N'Sem baixa', N'Não localizado')
                    AND (
                        ArConsultadoEm IS NULL
                        OR ArConsultadoEm < DATEADD(hour, -@horasSemBaixa, SYSUTCDATETIME())
                    )
                )
                OR (
                    ISNULL(DevolucaoLida, 0) = 0
                    AND StatusAr IS NOT NULL
                    AND ISNULL(DevolucaoFonte, N'') <> N'sgd2'
                )
                OR (
                    UPPER(LEFT(LTRIM(RTRIM(Arquivo)), 1)) IN (N'H', N'M')
                    AND StatusAr IN (N'Entregue', N'Devolvido ao Remetente', N'Destruído', N'Objeto Extraviado')
                    AND NULLIF(LTRIM(RTRIM(ImagemBlob)), N'') IS NULL
                    AND ArConsultadoEm IS NOT NULL
                    AND ArConsultadoEm < DATEADD(hour, -@horasSemBaixa, SYSUTCDATETIME())
                )
            )
            """
        };
        var texto = (q ?? "").Trim();
        if (texto.Length > 0)
        {
            filtros.Add("""
                (
                    Beneficiario COLLATE Latin1_General_CI_AI LIKE @like
                    OR Contrato COLLATE Latin1_General_CI_AI LIKE @like
                    OR QrCodeBoleto COLLATE Latin1_General_CI_AI LIKE @like
                    OR Cidade COLLATE Latin1_General_CI_AI LIKE @like
                    OR Cep COLLATE Latin1_General_CI_AI LIKE @like
                    OR Endereco COLLATE Latin1_General_CI_AI LIKE @like
                    OR Bairro COLLATE Latin1_General_CI_AI LIKE @like
                    OR FaixaRegistro COLLATE Latin1_General_CI_AI LIKE @like
                    OR Uf COLLATE Latin1_General_CI_AI LIKE @like
                    OR ListaPostagem COLLATE Latin1_General_CI_AI LIKE @like
                    OR MesReferencia COLLATE Latin1_General_CI_AI LIKE @like
                    OR DataPostagemFisica COLLATE Latin1_General_CI_AI LIKE @like
                    OR Arquivo COLLATE Latin1_General_CI_AI LIKE @like
                )
                """);
            param.Add("like", "%" + texto.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%");
        }

        var filtro = " WHERE " + string.Join(" AND ", filtros);
        var pendentes = await conn.ExecuteScalarAsync<int>(new CommandDefinition($"""
            SELECT COUNT(*)
              FROM (
                    SELECT LTRIM(RTRIM(FaixaRegistro)) AS Faixa
                      FROM {Tabela} WITH (NOLOCK)
                      {filtro}
                     GROUP BY LTRIM(RTRIM(FaixaRegistro))
                   ) d
            """, param, cancellationToken: ct));

        var linhas = (await conn.QueryAsync<FaixaPendente>(new CommandDefinition($"""
            SELECT LTRIM(RTRIM(FaixaRegistro)) AS FaixaRegistro, MAX(Arquivo) AS Arquivo
              FROM {Tabela} WITH (NOLOCK)
              {filtro}
             GROUP BY LTRIM(RTRIM(FaixaRegistro))
             ORDER BY MIN(CASE WHEN StatusAr IS NULL THEN 0 ELSE 1 END), MIN(Id)
             OFFSET 0 ROWS FETCH NEXT {Lote} ROWS ONLY
            """, param, cancellationToken: ct))).ToList();

        var invalidas = linhas.Where(x => x.FaixaRegistro.Trim().Length != 13).ToList();
        foreach (var invalida in invalidas)
        {
            await conn.ExecuteAsync(new CommandDefinition($"""
                UPDATE {Tabela}
                   SET StatusAr = @status,
                       MotivoDevolucao = NULL,
                       Situacao = NULL,
                       DevolucaoLida = 1,
                       DevolucaoFonte = N'sgd2',
                       ArConsultadoEm = SYSUTCDATETIME()
                 WHERE LTRIM(RTRIM(FaixaRegistro)) = @faixa
                """, new { status = "Faixa inválida", faixa = invalida.FaixaRegistro.Trim() }, cancellationToken: ct));
        }

        var pedido = linhas
            .Select(x => (Faixa: x.FaixaRegistro.Trim().ToUpperInvariant(), Hapvida: ExpedicaoOperadoraArquivo.UsaContaHapvida(x.Arquivo)))
            .Where(x => x.Faixa.Length == 13)
            .ToList();

        var resultados = pedido.Count == 0
            ? new List<CorreiosArResultado>()
            : (await CorreiosSgdConsulta.ConsultarAsync(cfg, pedido, ct)).ToList();

        foreach (var resultado in resultados)
        {
            await conn.ExecuteAsync(new CommandDefinition($"""
                UPDATE {Tabela}
                   SET StatusAr = @status,
                       MotivoDevolucao = CASE WHEN @lida = 1 THEN @motivo ELSE MotivoDevolucao END,
                       Situacao = CASE WHEN @lida = 1 THEN @situacao ELSE Situacao END,
                       DevolucaoLida = CASE WHEN @lida = 1 THEN 1 ELSE DevolucaoLida END,
                       DevolucaoFonte = CASE WHEN @lida = 1 THEN N'sgd2' ELSE DevolucaoFonte END,
                       ImagemBlob = COALESCE(@blob, ImagemBlob),
                       ArConsultadoEm = SYSUTCDATETIME()
                 WHERE LTRIM(RTRIM(FaixaRegistro)) = @faixa
                """, new
            {
                status = resultado.Status,
                motivo = resultado.MotivoDevolucao,
                situacao = resultado.Situacao,
                lida = resultado.DevolucaoLida,
                blob = resultado.ImagemBlob,
                faixa = resultado.Faixa
            }, cancellationToken: ct));
        }

        var consultados = resultados.Count + invalidas.Count;
        return new ExpedicaoArLoteResultado
        {
            Consultados = consultados,
            ComImagem = resultados.Count(x => !string.IsNullOrWhiteSpace(x.ImagemBlob)),
            Pendentes = Math.Max(0, pendentes - consultados)
        };
    }

    private static async Task<ExpedicaoArLoteResultado?> RelerImagensAsync(
        IConfiguration cfg,
        SqlConnection conn,
        CancellationToken ct)
    {
        var filtro = """
            WHERE NULLIF(LTRIM(RTRIM(ImagemBlob)), '') IS NOT NULL
              AND ISNULL(DevolucaoLida, 0) = 0
            """;
        var pendentes = await conn.ExecuteScalarAsync<int>(new CommandDefinition($"""
            SELECT COUNT(*)
              FROM (
                    SELECT LTRIM(RTRIM(FaixaRegistro)) AS Faixa
                      FROM {Tabela} WITH (NOLOCK)
                      {filtro}
                     GROUP BY LTRIM(RTRIM(FaixaRegistro))
                   ) d
            """, cancellationToken: ct));
        if (pendentes == 0)
            return null;

        var linhas = (await conn.QueryAsync<FaixaImagem>(new CommandDefinition($"""
            SELECT LTRIM(RTRIM(FaixaRegistro)) AS FaixaRegistro,
                   MAX(ImagemBlob) AS ImagemBlob,
                   MAX(StatusAr) AS StatusAr
              FROM {Tabela} WITH (NOLOCK)
              {filtro}
             GROUP BY LTRIM(RTRIM(FaixaRegistro))
             ORDER BY MIN(Id)
             OFFSET 0 ROWS FETCH NEXT {Lote} ROWS ONLY
            """, cancellationToken: ct))).ToList();

        var atualizados = 0;
        foreach (var linha in linhas)
        {
            var jpeg = await BaixarBlobAsync(cfg, linha.ImagemBlob, ct);
            if (jpeg is null)
                continue;
            var motivo = ExpedicaoArMotivoDevolucao.Ler(jpeg);
            var limparBaixa = ExpedicaoArMotivoDevolucao.EhStatusGerado(linha.StatusAr);
            await conn.ExecuteAsync(new CommandDefinition($"""
                UPDATE {Tabela}
                   SET MotivoDevolucao = @motivo,
                       DevolucaoLida = 1,
                       StatusAr = CASE WHEN @limpar = 1 THEN NULL ELSE StatusAr END,
                       ArConsultadoEm = CASE WHEN @limpar = 1 THEN NULL ELSE ArConsultadoEm END
                 WHERE LTRIM(RTRIM(FaixaRegistro)) = @faixa
                """, new { motivo, limpar = limparBaixa, faixa = linha.FaixaRegistro.Trim() }, cancellationToken: ct));
            atualizados++;
        }

        var horas = Math.Max(1, cfg.GetValue("CorreiosSgd:IntervaloSemBaixaHoras", 6));
        var correios = await conn.ExecuteScalarAsync<int>(new CommandDefinition($"""
            SELECT COUNT(*)
              FROM (
                    SELECT LTRIM(RTRIM(FaixaRegistro)) AS Faixa
                      FROM {Tabela} WITH (NOLOCK)
                     WHERE NULLIF(LTRIM(RTRIM(FaixaRegistro)), '') IS NOT NULL
                       AND (
                            StatusAr IS NULL
                            OR (
                                StatusAr = N'Sem baixa'
                                AND (
                                    ArConsultadoEm IS NULL
                                    OR ArConsultadoEm < DATEADD(hour, -@horas, SYSUTCDATETIME())
                                )
                            )
                            OR (
                                ISNULL(DevolucaoLida, 0) = 0
                                AND StatusAr IS NOT NULL
                                AND StatusAr <> N'Sem baixa'
                                AND NULLIF(LTRIM(RTRIM(ImagemBlob)), '') IS NULL
                            )
                       )
                     GROUP BY LTRIM(RTRIM(FaixaRegistro))
                   ) d
            """, new { horas }, cancellationToken: ct));

        return new ExpedicaoArLoteResultado
        {
            Consultados = atualizados,
            ComImagem = atualizados,
            Pendentes = Math.Max(0, pendentes - atualizados) + correios
        };
    }

    private static async Task<byte[]?> BaixarBlobAsync(IConfiguration cfg, string? path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        var conn = cfg["AzureStorage:ConnectionString"];
        var container = cfg["AzureStorage:Container"];
        if (string.IsNullOrWhiteSpace(conn) || string.IsNullOrWhiteSpace(container))
            return null;
        var blob = new Azure.Storage.Blobs.BlobContainerClient(conn, container).GetBlobClient(path);
        if (!await blob.ExistsAsync(ct))
            return null;
        var download = await blob.DownloadContentAsync(ct);
        return download.Value.Content.ToArray();
    }

    private sealed class FaixaImagem
    {
        public string FaixaRegistro { get; set; } = "";
        public string? ImagemBlob { get; set; }
        public string? StatusAr { get; set; }
    }

    private sealed class FaixaPendente
    {
        public string FaixaRegistro { get; set; } = "";
        public string? Arquivo { get; set; }
    }

    private static async Task GarantirColunasAsync(SqlConnection conn, CancellationToken ct)
    {
        string[] colunas =
        [
            """
            IF COL_LENGTH('dbo.ExpedicaoBoletoAcomp', 'Arquivo') IS NULL
                ALTER TABLE dbo.ExpedicaoBoletoAcomp ADD Arquivo NVARCHAR(120) NULL;
            """,
            """
            IF COL_LENGTH('dbo.ExpedicaoBoletoAcomp', 'StatusAr') IS NULL
                ALTER TABLE dbo.ExpedicaoBoletoAcomp ADD StatusAr NVARCHAR(80) NULL;
            """,
            """
            IF COL_LENGTH('dbo.ExpedicaoBoletoAcomp', 'ImagemBlob') IS NULL
                ALTER TABLE dbo.ExpedicaoBoletoAcomp ADD ImagemBlob NVARCHAR(400) NULL;
            """,
            """
            IF COL_LENGTH('dbo.ExpedicaoBoletoAcomp', 'ArConsultadoEm') IS NULL
                ALTER TABLE dbo.ExpedicaoBoletoAcomp ADD ArConsultadoEm DATETIME2(0) NULL;
            """,
            """
            IF COL_LENGTH('dbo.ExpedicaoBoletoAcomp', 'MotivoDevolucao') IS NULL
                ALTER TABLE dbo.ExpedicaoBoletoAcomp ADD MotivoDevolucao NVARCHAR(160) NULL;
            ELSE IF EXISTS (
                SELECT 1
                  FROM sys.columns
                 WHERE object_id = OBJECT_ID('dbo.ExpedicaoBoletoAcomp')
                   AND name = 'MotivoDevolucao'
                   AND max_length < 320
            )
                ALTER TABLE dbo.ExpedicaoBoletoAcomp ALTER COLUMN MotivoDevolucao NVARCHAR(160) NULL;
            """,
            """
            IF COL_LENGTH('dbo.ExpedicaoBoletoAcomp', 'DevolucaoLida') IS NULL
                ALTER TABLE dbo.ExpedicaoBoletoAcomp ADD DevolucaoLida BIT NOT NULL
                    CONSTRAINT DF_ExpedicaoBoletoAcomp_DevolucaoLida DEFAULT (0);
            """,
            """
            IF COL_LENGTH('dbo.ExpedicaoBoletoAcomp', 'DevolucaoFonte') IS NULL
                ALTER TABLE dbo.ExpedicaoBoletoAcomp ADD DevolucaoFonte NVARCHAR(10) NULL;
            """,
            """
            IF COL_LENGTH('dbo.ExpedicaoBoletoAcomp', 'Situacao') IS NULL
                ALTER TABLE dbo.ExpedicaoBoletoAcomp ADD Situacao NVARCHAR(80) NULL;
            """,
            """
            UPDATE dbo.ExpedicaoBoletoAcomp
               SET DevolucaoLida = 0
             WHERE StatusAr IS NOT NULL
               AND ISNULL(DevolucaoFonte, N'') <> N'sgd2';
            """
        ];
        foreach (var sql in colunas)
            await conn.ExecuteAsync(new CommandDefinition(sql, cancellationToken: ct));
    }
}
