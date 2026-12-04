using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using SendDoc.Api.Services.Expedicao;

namespace SendDoc.Api;

public sealed class ExpedicaoDevolucaoRow
{
    public long Id { get; set; }
    public string? Identificador { get; set; }
    public string? Operadora { get; set; }
    public string? Cliente { get; set; }
    public string? Contrato { get; set; }
    public string? Endereco { get; set; }
    public string? Bairro { get; set; }
    public string? Cep { get; set; }
    public string? Cidade { get; set; }
    public string? Uf { get; set; }
    public string? DataVencimento { get; set; }
    public string? MotivoDevolucao { get; set; }
    public string? UsuarioInclusao { get; set; }
    public string? DataInclusao { get; set; }
    public string FileName { get; set; } = "";
    public string ImportedBy { get; set; } = "";
    public DateTime ImportedAt { get; set; }
}

public sealed class ExpedicaoMotivoResumo
{
    public string? Motivo { get; set; }
    public long Qtd { get; set; }
}

public sealed class ExpedicaoConsultaArPedido
{
    public string? Q { get; set; }
}

public sealed class DevolucaoChaveExistente
{
    public string? Identificador { get; set; }
    public string? Contrato { get; set; }
}

public sealed class ExpedicaoBoletoRow
{
    public long Id { get; set; }
    public string? QrCodeBoleto { get; set; }
    public string? Contrato { get; set; }
    public string? Beneficiario { get; set; }
    public string? Endereco { get; set; }
    public string? Bairro { get; set; }
    public string? Cidade { get; set; }
    public string? Uf { get; set; }
    public string? Cep { get; set; }
    public string? FaixaRegistro { get; set; }
    public string? MesReferencia { get; set; }
    public string? DataPostagemFisica { get; set; }
    public string? ListaPostagem { get; set; }
    public string? Arquivo { get; set; }
    public string? Operadora { get; set; }
    public string? StatusAr { get; set; }
    public string? MotivoDevolucao { get; set; }
    public string? Situacao { get; set; }
    public string? ImagemBlob { get; set; }
    public string FileName { get; set; } = "";
    public string ImportedBy { get; set; } = "";
    public DateTime ImportedAt { get; set; }
}

public static class ExpedicaoAcompanhamentoEndpoints
{
    private const long MaxUploadBytes = 15_000_000;
    private const string MissingTables =
        "Tabelas de expedicao nao encontradas. Execute sql/2026-10-15_create_expedicao_acompanhamento.sql.";

    public static void MapExpedicaoAcompanhamentoEndpoints(this WebApplication app)
    {
        MapProcesso(
            app,
            "/api/expedicao/devolucao-eletronica",
            ExpedicaoProcessoKind.DevolucaoEletronica,
            "dbo.ExpedicaoDevolucaoEletronica",
            """
            Identificador, Operadora, Cliente, Contrato, Endereco, Bairro, Cep, Cidade, Uf,
            DataVencimento, MotivoDevolucao, UsuarioInclusao, DataInclusao
            """,
            """
            Identificador, Operadora, Cliente, Contrato, Endereco, Bairro, Cep, Cidade, Uf,
            DataVencimento, MotivoDevolucao, UsuarioInclusao, DataInclusao,
            FileName, ImportedBy, ImportedAt
            """,
            """
            Cliente, Contrato, Identificador, Operadora, Cidade, Cep, Endereco, Bairro, MotivoDevolucao, Uf, DataVencimento
            """);

        MapProcesso(
            app,
            "/api/expedicao/boleto-acomp",
            ExpedicaoProcessoKind.BoletoAcomp,
            "dbo.ExpedicaoBoletoAcomp",
            """
            QrCodeBoleto, Contrato, Beneficiario, Endereco, Bairro, Cidade, Uf, Cep,
            FaixaRegistro, MesReferencia, DataPostagemFisica, ListaPostagem, Arquivo
            """,
            """
            QrCodeBoleto, Contrato, Beneficiario, Endereco, Bairro, Cidade, Uf, Cep,
            FaixaRegistro, MesReferencia, DataPostagemFisica, ListaPostagem, Arquivo,
            StatusAr, MotivoDevolucao, Situacao, ImagemBlob,
            FileName, ImportedBy, ImportedAt
            """,
            """
            Beneficiario, Contrato, QrCodeBoleto, Cidade, Cep, Endereco, Bairro, FaixaRegistro, Uf,
            ListaPostagem, MesReferencia, DataPostagemFisica, Arquivo
            """);
    }

    private static void MapProcesso(
        WebApplication app,
        string route,
        ExpedicaoProcessoKind kind,
        string table,
        string insertColumns,
        string selectColumns,
        string searchColumns)
    {
        app.MapGet(route, async (HttpContext ctx, IConfiguration cfg, CancellationToken ct) =>
        {
            var qs = ctx.Request.Query;
            var q = (qs["q"].ToString() ?? "").Trim();
            var page = int.TryParse(qs["page"], out var p) && p > 0 ? p : 1;
            var pageSize = int.TryParse(qs["pageSize"], out var ps) && ps > 0 ? Math.Min(ps, 100) : 25;
            var offset = (page - 1) * pageSize;

            var vencimento = kind == ExpedicaoProcessoKind.DevolucaoEletronica
                ? (qs["vencimento"].ToString() ?? "").Trim()
                : "";
            var operadora = kind == ExpedicaoProcessoKind.BoletoAcomp
                ? (qs["operadora"].ToString() ?? "").Trim()
                : "";
            var param = new DynamicParameters();
            param.Add("offset", offset);
            param.Add("pageSize", pageSize);
            var where = SearchWhere(searchColumns, q, vencimento, param, operadora);

            var sqlCount = $"SELECT COUNT_BIG(*) FROM {table} WITH (NOLOCK){where};";
            var sqlPage = $"""
                SELECT Id, {selectColumns}
                FROM {table} WITH (NOLOCK)
                {where}
                ORDER BY Id DESC
                OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY;
                """;

            try
            {
                await using var conn = Open(cfg);
                if (kind == ExpedicaoProcessoKind.DevolucaoEletronica)
                    await EnsureDevolucaoAsync(conn, ct);
                if (kind == ExpedicaoProcessoKind.BoletoAcomp)
                    await EnsureBoletoAsync(conn, ct);

                if (kind == ExpedicaoProcessoKind.DevolucaoEletronica)
                {
                    var total = await conn.ExecuteScalarAsync<long>(new CommandDefinition(sqlCount, param, cancellationToken: ct));
                    var items = (await conn.QueryAsync<ExpedicaoDevolucaoRow>(new CommandDefinition(sqlPage, param, cancellationToken: ct))).ToList();
                    foreach (var item in items)
                    {
                        var resolved = ExpedicaoOperadora.Resolve(item.Identificador);
                        item.Identificador = resolved.Identificador;
                        if (string.IsNullOrWhiteSpace(item.Operadora))
                            item.Operadora = resolved.Operadora;
                    }

                    var motivos = (await conn.QueryAsync<ExpedicaoMotivoResumo>(new CommandDefinition($"""
                        SELECT
                            ISNULL(NULLIF(LTRIM(RTRIM(MotivoDevolucao)), ''), N'(sem motivo)') AS Motivo,
                            COUNT_BIG(*) AS Qtd
                          FROM {table} WITH (NOLOCK)
                         {where}
                         GROUP BY ISNULL(NULLIF(LTRIM(RTRIM(MotivoDevolucao)), ''), N'(sem motivo)')
                         ORDER BY Qtd DESC
                        """, param, cancellationToken: ct)))
                        .Select(x => new { motivo = x.Motivo, qtd = x.Qtd })
                        .ToList();
                    var vencimentos = (await conn.QueryAsync<string>(new CommandDefinition($"""
                        SELECT DataVencimento
                          FROM (
                            SELECT DISTINCT LTRIM(RTRIM(DataVencimento)) AS DataVencimento
                              FROM {table} WITH (NOLOCK)
                             WHERE NULLIF(LTRIM(RTRIM(DataVencimento)), '') IS NOT NULL
                          ) d
                         ORDER BY TRY_CONVERT(date, DataVencimento, 103), DataVencimento
                        """, cancellationToken: ct))).ToList();
                    return Results.Ok(new { items, total, page, pageSize, motivos, vencimentos });
                }

                var totalBoleto = await conn.ExecuteScalarAsync<long>(new CommandDefinition(sqlCount, param, cancellationToken: ct));
                var itemsBoleto = (await conn.QueryAsync<ExpedicaoBoletoRow>(new CommandDefinition(sqlPage, param, cancellationToken: ct))).ToList();
                foreach (var item in itemsBoleto)
                    item.Operadora = ExpedicaoOperadoraArquivo.Nome(item.Arquivo);
                return Results.Ok(new { items = itemsBoleto, total = totalBoleto, page, pageSize });
            }
            catch (SqlException ex) when (ex.Number is 208 or 4060)
            {
                return Results.Problem(detail: MissingTables, title: "database_error", statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        if (kind == ExpedicaoProcessoKind.DevolucaoEletronica)
        {
            app.MapGet(route + "/export", async (HttpContext ctx, IConfiguration cfg, CancellationToken ct) =>
            {
                var qs = ctx.Request.Query;
                var q = (qs["q"].ToString() ?? "").Trim();
                var vencimento = (qs["vencimento"].ToString() ?? "").Trim();
                var param = new DynamicParameters();
                var where = SearchWhere(searchColumns, q, vencimento, param);
                var sql = $"""
                    SELECT Identificador, Cliente, Contrato, Endereco, Bairro, Cep, Cidade, Uf,
                           DataVencimento, MotivoDevolucao
                      FROM {table} WITH (NOLOCK)
                     {where}
                     ORDER BY TRY_CONVERT(date, LTRIM(RTRIM(DataVencimento)), 103), Cliente, Id
                    """;

                try
                {
                    await using var conn = Open(cfg);
                    await EnsureDevolucaoAsync(conn, ct);
                    var rows = (await conn.QueryAsync<ExpedicaoDevolucaoRow>(new CommandDefinition(sql, param, cancellationToken: ct))).ToList();
                    var csv = new System.Text.StringBuilder();
                    csv.AppendLine("Identificador;Cliente;Contrato;Endereço;bairro;cep;Cidade;UF;Data de Vencimento;Motivo de Devolução");
                    foreach (var row in rows)
                    {
                        var identificador = ExpedicaoOperadora.Resolve(row.Identificador).Identificador ?? row.Identificador;
                        csv.Append(Csv(identificador)).Append(';')
                           .Append(Csv(row.Cliente)).Append(';')
                           .Append(Csv(row.Contrato)).Append(';')
                           .Append(Csv(row.Endereco)).Append(';')
                           .Append(Csv(row.Bairro)).Append(';')
                           .Append(Csv(row.Cep)).Append(';')
                           .Append(Csv(row.Cidade)).Append(';')
                           .Append(Csv(row.Uf)).Append(';')
                           .Append(Csv(row.DataVencimento)).Append(';')
                           .Append(Csv(row.MotivoDevolucao))
                           .AppendLine();
                    }

                    var nome = string.IsNullOrEmpty(vencimento)
                        ? "devolucao-eletronica.csv"
                        : "devolucao-eletronica-" + vencimento.Replace("/", "-", StringComparison.Ordinal) + ".csv";
                    return Results.File(
                        System.Text.Encoding.Latin1.GetBytes(csv.ToString()),
                        "text/csv; charset=iso-8859-1",
                        nome);
                }
                catch (SqlException ex) when (ex.Number is 208 or 4060)
                {
                    return Results.Problem(detail: MissingTables, title: "database_error", statusCode: StatusCodes.Status500InternalServerError);
                }
            }).RequireAuthorization();
        }

        if (kind == ExpedicaoProcessoKind.BoletoAcomp)
        {
            app.MapGet(route + "/export", async (HttpContext ctx, IConfiguration cfg, CancellationToken ct) =>
            {
                var q = (ctx.Request.Query["q"].ToString() ?? "").Trim();
                var operadora = (ctx.Request.Query["operadora"].ToString() ?? "").Trim();
                var param = new DynamicParameters();
                var where = SearchWhere(searchColumns, q, "", param, operadora);
                var sql = $"""
                    SELECT QrCodeBoleto, Contrato, Beneficiario, Endereco, Bairro, Cidade, Uf, Cep,
                           FaixaRegistro, MesReferencia, DataPostagemFisica, ListaPostagem, Arquivo,
                           StatusAr, MotivoDevolucao, Situacao
                      FROM {table} WITH (NOLOCK)
                     {where}
                     ORDER BY Beneficiario, Id
                    """;

                try
                {
                    await using var conn = Open(cfg);
                    await EnsureBoletoAsync(conn, ct);
                    var rows = (await conn.QueryAsync<ExpedicaoBoletoRow>(new CommandDefinition(sql, param, cancellationToken: ct))).ToList();
                    var csv = new System.Text.StringBuilder();
                    csv.AppendLine("QR CODE BOLETO;CONTRATO;BENEFICIARIO;ENDEREÇO;BAIRRO;CIDADE;UF;CEP;Faixa_Registro;Mês referencia;Postagem;Lista;Arquivo;Operadora;Status;Motivo de devolução;Situação");
                    foreach (var row in rows)
                    {
                        csv.Append(Csv(row.QrCodeBoleto)).Append(';')
                           .Append(Csv(row.Contrato)).Append(';')
                           .Append(Csv(row.Beneficiario)).Append(';')
                           .Append(Csv(row.Endereco)).Append(';')
                           .Append(Csv(row.Bairro)).Append(';')
                           .Append(Csv(row.Cidade)).Append(';')
                           .Append(Csv(row.Uf)).Append(';')
                           .Append(Csv(row.Cep)).Append(';')
                           .Append(Csv(row.FaixaRegistro)).Append(';')
                           .Append(Csv(row.MesReferencia)).Append(';')
                           .Append(Csv(row.DataPostagemFisica)).Append(';')
                           .Append(Csv(row.ListaPostagem)).Append(';')
                           .Append(Csv(row.Arquivo)).Append(';')
                           .Append(Csv(ExpedicaoOperadoraArquivo.Nome(row.Arquivo))).Append(';')
                           .Append(Csv(row.StatusAr)).Append(';')
                           .Append(Csv(row.MotivoDevolucao)).Append(';')
                           .Append(Csv(row.Situacao))
                           .AppendLine();
                    }

                    return Results.File(
                        System.Text.Encoding.Latin1.GetBytes(csv.ToString()),
                        "text/csv; charset=iso-8859-1",
                        "boleto-acomp.csv");
                }
                catch (SqlException ex) when (ex.Number is 208 or 4060)
                {
                    return Results.Problem(detail: MissingTables, title: "database_error", statusCode: StatusCodes.Status500InternalServerError);
                }
            }).RequireAuthorization();
        }

        if (kind == ExpedicaoProcessoKind.BoletoAcomp)
        {
            app.MapPost(route + "/consultar-ar", async (HttpContext ctx, IConfiguration cfg, CancellationToken ct) =>
            {
                var body = await ctx.Request.ReadFromJsonAsync<ExpedicaoConsultaArPedido>(ct) ?? new ExpedicaoConsultaArPedido();
                try
                {
                    var lote = await ExpedicaoArAtualizacao.ExecutarAsync(cfg, body.Q, ct);
                    return Results.Ok(new
                    {
                        consultados = lote.Consultados,
                        comImagem = lote.ComImagem,
                        pendentes = lote.Pendentes
                    });
                }
                catch (InvalidOperationException ex)
                {
                    return Results.BadRequest(new { message = ex.Message });
                }
                catch (SqlException ex) when (ex.Number is 208 or 4060)
                {
                    return Results.Problem(detail: MissingTables, title: "database_error", statusCode: StatusCodes.Status500InternalServerError);
                }
            }).RequireAuthorization();

            app.MapGet(route + "/{id:long}/ar-imagem", async (long id, IConfiguration cfg, CancellationToken ct) =>
            {
                try
                {
                    await using var conn = Open(cfg);
                    await EnsureBoletoAsync(conn, ct);
                    var path = await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
                        $"SELECT ImagemBlob FROM {table} WITH (NOLOCK) WHERE Id = @id",
                        new { id }, cancellationToken: ct));
                    if (string.IsNullOrWhiteSpace(path))
                        return Results.NotFound();

                    var connStr = cfg["AzureStorage:ConnectionString"];
                    var container = cfg["AzureStorage:Container"];
                    if (string.IsNullOrWhiteSpace(connStr) || string.IsNullOrWhiteSpace(container))
                        return Results.Problem(detail: "Azure Storage nao configurado.", statusCode: StatusCodes.Status500InternalServerError);

                    var blob = new Azure.Storage.Blobs.BlobContainerClient(connStr, container).GetBlobClient(path);
                    if (!await blob.ExistsAsync(ct))
                        return Results.NotFound();
                    var download = await blob.DownloadStreamingAsync(cancellationToken: ct);
                    return Results.File(download.Value.Content, "image/jpeg", Path.GetFileName(path));
                }
                catch (SqlException ex) when (ex.Number is 208 or 4060)
                {
                    return Results.Problem(detail: MissingTables, title: "database_error", statusCode: StatusCodes.Status500InternalServerError);
                }
            }).RequireAuthorization();
        }

        app.MapPost(route + "/import", async (HttpContext ctx, IConfiguration cfg, CancellationToken ct) =>
        {
            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { message = "Envie o arquivo no formato multipart." });

            var form = await ctx.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { message = "Selecione um arquivo .txt ou .csv." });
            if (file.Length > MaxUploadBytes)
                return Results.BadRequest(new { message = "Arquivo maior que 15 MB." });

            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (ext is not ".txt" and not ".csv")
                return Results.BadRequest(new { message = "Use um arquivo .txt ou .csv separado por ponto e virgula. Planilha .xlsx precisa ser salva como CSV." });

            await using var upload = file.OpenReadStream();
            using var ms = new MemoryStream();
            await upload.CopyToAsync(ms, ct);

            ExpedicaoParsedFile parsed;
            try
            {
                parsed = ExpedicaoArquivoParser.Parse(ms.ToArray(), kind);
            }
            catch (InvalidDataException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }

            var importId = Guid.NewGuid();
            var importedAt = DateTime.UtcNow;
            var fileName = Clip(Path.GetFileName(file.FileName), 260) ?? "arquivo.txt";
            var importedBy = Clip(ctx.User?.Identity?.Name, 200) ?? "desconhecido";
            var businessColumns = insertColumns
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var tableData = new DataTable();
            tableData.Columns.Add("ImportId", typeof(Guid));
            tableData.Columns.Add("FileName", typeof(string));
            tableData.Columns.Add("ImportedBy", typeof(string));
            tableData.Columns.Add("ImportedAt", typeof(DateTime));
            foreach (var column in businessColumns)
                tableData.Columns.Add(column, typeof(string));

            var preparados = new List<object[]>();
            foreach (var row in parsed.Rows)
            {
                row.TryGetValue("Identificador", out var rawIdentificador);
                var resolved = kind == ExpedicaoProcessoKind.DevolucaoEletronica
                    ? ExpedicaoOperadora.Resolve(rawIdentificador)
                    : default;
                var values = new object[4 + businessColumns.Length];
                values[0] = importId;
                values[1] = fileName;
                values[2] = importedBy;
                values[3] = importedAt;
                for (var i = 0; i < businessColumns.Length; i++)
                {
                    var column = businessColumns[i];
                    string? value = column switch
                    {
                        "Identificador" when kind == ExpedicaoProcessoKind.DevolucaoEletronica => resolved.Identificador,
                        "Operadora" when kind == ExpedicaoProcessoKind.DevolucaoEletronica => resolved.Operadora,
                        _ => row.TryGetValue(column, out var raw) ? raw : null
                    };
                    values[4 + i] = value is not null ? value : DBNull.Value;
                }
                preparados.Add(values);
            }

            var duplicados = 0;
            try
            {
                await using var conn = Open(cfg);
                await conn.OpenAsync(ct);
                if (kind == ExpedicaoProcessoKind.DevolucaoEletronica)
                    await EnsureDevolucaoAsync(conn, ct);
                if (kind == ExpedicaoProcessoKind.BoletoAcomp)
                    await EnsureBoletoAsync(conn, ct);

                var jaGravados = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (kind == ExpedicaoProcessoKind.DevolucaoEletronica)
                {
                    var existentes = await conn.QueryAsync<DevolucaoChaveExistente>(new CommandDefinition(
                        $"SELECT Identificador, Contrato FROM {table} WHERE Identificador IS NOT NULL AND Contrato IS NOT NULL",
                        cancellationToken: ct));
                    foreach (var existente in existentes)
                    {
                        var chave = ChaveDevolucao(existente.Identificador, existente.Contrato);
                        if (chave is not null)
                            jaGravados.Add(chave);
                    }
                }

                var identificadorIndex = Array.IndexOf(businessColumns, "Identificador");
                var contratoIndex = Array.IndexOf(businessColumns, "Contrato");
                foreach (var values in preparados)
                {
                    if (kind == ExpedicaoProcessoKind.DevolucaoEletronica
                        && identificadorIndex >= 0
                        && contratoIndex >= 0)
                    {
                        var chave = ChaveDevolucao(
                            values[4 + identificadorIndex] as string,
                            values[4 + contratoIndex] as string);
                        if (chave is not null && !jaGravados.Add(chave))
                        {
                            duplicados++;
                            continue;
                        }
                    }
                    tableData.Rows.Add(values);
                }

                if (tableData.Rows.Count > 0)
                {
                await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
                using (var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.CheckConstraints, tx)
                {
                    DestinationTableName = table,
                    BatchSize = 500,
                    BulkCopyTimeout = 120
                })
                {
                    foreach (DataColumn column in tableData.Columns)
                        bulk.ColumnMappings.Add(column.ColumnName, column.ColumnName);
                    await bulk.WriteToServerAsync(tableData, ct);
                }

                await tx.CommitAsync(ct);
                }
            }
            catch (SqlException ex) when (ex.Number is 208 or 4060)
            {
                return Results.Problem(detail: MissingTables, title: "database_error", statusCode: StatusCodes.Status500InternalServerError);
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                return Results.BadRequest(new { message = "Parte dessas linhas já estava importada. Importe o arquivo de novo para gravar só o que falta." });
            }

            return Results.Ok(new
            {
                importId,
                fileName,
                inserted = tableData.Rows.Count,
                skipped = parsed.Skipped + duplicados,
                duplicados,
                importedAt
            });
        }).RequireAuthorization();
    }

    private static string SearchWhere(string searchColumns, string? q, string? vencimento, DynamicParameters param, string? operadora = null)
    {
        var filters = new List<string>();
        if (!string.IsNullOrWhiteSpace(q))
        {
            filters.Add("(" + string.Join(" OR ", searchColumns
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(col => $"{col} COLLATE Latin1_General_CI_AI LIKE @like")) + ")");
            param.Add("like", ToLike(q));
        }

        if (!string.IsNullOrWhiteSpace(vencimento))
        {
            filters.Add("LTRIM(RTRIM(DataVencimento)) = @vencimento");
            param.Add("vencimento", vencimento.Trim());
        }

        var filtroOperadora = ExpedicaoOperadoraArquivo.FiltroSql(operadora);
        if (!string.IsNullOrWhiteSpace(filtroOperadora))
            filters.Add(filtroOperadora);

        return filters.Count == 0 ? "" : " WHERE " + string.Join(" AND ", filters);
    }

    private static string? ChaveDevolucao(string? identificador, string? contrato)
    {
        var id = identificador?.Trim();
        var numero = contrato?.Trim();
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(numero))
            return null;
        return id.ToUpperInvariant() + "\u001f" + numero.ToUpperInvariant();
    }

    private static string Csv(string? value)
    {
        var text = value?.Trim() ?? "";
        if (text.Contains(';') || text.Contains('"') || text.Contains('\n') || text.Contains('\r'))
            return "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        return text;
    }

    private static int _devolucaoSchemaReady;

    private static async Task EnsureDevolucaoAsync(SqlConnection conn, CancellationToken ct)
    {
        if (Volatile.Read(ref _devolucaoSchemaReady) == 1)
            return;

        const string criarColuna = """
            IF COL_LENGTH('dbo.ExpedicaoDevolucaoEletronica', 'Operadora') IS NULL
                ALTER TABLE dbo.ExpedicaoDevolucaoEletronica ADD Operadora NVARCHAR(80) NULL;
            """;
        const string preencher = """
            UPDATE dbo.ExpedicaoDevolucaoEletronica
               SET Operadora = CASE LEFT(LTRIM(RTRIM(Identificador)), 10)
                        WHEN '0065633040' THEN N'Hapvida'
                        ELSE LEFT(LTRIM(RTRIM(Identificador)), 10)
                    END,
                   Identificador = LEFT(LTRIM(RTRIM(Identificador)), 15)
             WHERE Identificador IS NOT NULL
               AND (
                    LEN(LTRIM(RTRIM(Identificador))) > 15
                    OR Operadora IS NULL
               );
            """;

        const string deduplicar = """
            WITH repetidos AS (
                SELECT Id,
                       ROW_NUMBER() OVER (
                           PARTITION BY Identificador, Contrato
                           ORDER BY ImportedAt, Id) AS n
                  FROM dbo.ExpedicaoDevolucaoEletronica
                 WHERE NULLIF(LTRIM(RTRIM(Identificador)), N'') IS NOT NULL
                   AND NULLIF(LTRIM(RTRIM(Contrato)), N'') IS NOT NULL
            )
            DELETE FROM repetidos WHERE n > 1;
            """;
        const string indiceUnico = """
            IF NOT EXISTS (
                SELECT 1 FROM sys.indexes
                 WHERE name = N'UX_ExpedicaoDevolucaoEletronica_IdentificadorContrato'
                   AND object_id = OBJECT_ID(N'dbo.ExpedicaoDevolucaoEletronica'))
            CREATE UNIQUE INDEX UX_ExpedicaoDevolucaoEletronica_IdentificadorContrato
                ON dbo.ExpedicaoDevolucaoEletronica (Identificador, Contrato)
                WHERE Identificador IS NOT NULL AND Contrato IS NOT NULL;
            """;

        await conn.ExecuteAsync(new CommandDefinition(criarColuna, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition(preencher, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition(deduplicar, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition(indiceUnico, cancellationToken: ct));
        Volatile.Write(ref _devolucaoSchemaReady, 1);
    }

    private static int _boletoSchemaReady;

    private static async Task EnsureBoletoAsync(SqlConnection conn, CancellationToken ct)
    {
        if (Volatile.Read(ref _boletoSchemaReady) == 1)
            return;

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
            """
        ];
        foreach (var sql in colunas)
            await conn.ExecuteAsync(new CommandDefinition(sql, cancellationToken: ct));
        Volatile.Write(ref _boletoSchemaReady, 1);
    }

    private static SqlConnection Open(IConfiguration cfg)
    {
        var cs = cfg.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(cs))
            throw new InvalidOperationException("DefaultConnection nao configurada.");
        return new SqlConnection(cs);
    }

    private static string ToLike(string q)
    {
        var escaped = q.Trim()
            .Replace("[", "[[]", StringComparison.Ordinal)
            .Replace("%", "[%]", StringComparison.Ordinal)
            .Replace("_", "[_]", StringComparison.Ordinal);
        return "%" + escaped + "%";
    }

    private static string? Clip(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }
}
