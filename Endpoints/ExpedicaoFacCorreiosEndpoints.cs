using System.Data;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Dapper;
using Microsoft.Data.SqlClient;
using SendDoc.Api.Services.Expedicao;

namespace SendDoc.Api;

public sealed class ExpedicaoFacLoteRow
{
    public string Lote { get; set; } = "";
    public string? Contrato { get; set; }
    public string? CartaoPostagem { get; set; }
    public string? Vencimento { get; set; }
    public string? Operadora { get; set; }
    public string? DataPostagem { get; set; }
    public int TotalGeral { get; set; }
    public string? Status { get; set; }
    public int Arquivos { get; set; }
    public string? ListaArquivo { get; set; }
}

public sealed class ExpedicaoFacLinhaRow
{
    public long Id { get; set; }
    public string? Contrato { get; set; }
    public string? CartaoPostagem { get; set; }
    public string? Vencimento { get; set; }
    public string? Operadora { get; set; }
    public string? ArquivoEntrada { get; set; }
    public string Lote { get; set; } = "";
    public string? DataPostagem { get; set; }
    public int QtdLocal { get; set; }
    public int QtdEstadual { get; set; }
    public int QtdNacional { get; set; }
    public int TotalGeral { get; set; }
    public string? Status { get; set; }
    public string? MotivoCancelamento { get; set; }
}

public sealed class ExpedicaoFacStatusPedido
{
    public string? Lote { get; set; }
    public string? Motivo { get; set; }
}

public static class ExpedicaoFacCorreiosEndpoints
{
    private const long MaxPlanilhaBytes = 32_000_000;
    private const long MaxPdfBytes = 20_000_000;
    private const string Tabela = "dbo.ExpedicaoFacCorreios";
    private const string TabelaLista = "dbo.ExpedicaoFacCorreiosLista";
    private static int _schemaReady;

    public static void MapExpedicaoFacCorreiosEndpoints(this WebApplication app)
    {
        app.MapGet("/api/expedicao/fac-correios", async (
            IConfiguration cfg,
            string? q,
            string? operadora,
            int? page,
            int? pageSize,
            CancellationToken ct) =>
        {
            var atual = page is > 0 ? page.Value : 1;
            var tamanho = pageSize is > 0 and <= 100 ? pageSize.Value : 50;
            var param = new DynamicParameters();
            param.Add("off", (atual - 1) * tamanho);
            param.Add("pageSize", tamanho);
            var filtro = Filtro(q, operadora, param);
            try
            {
                await using var conn = Open(cfg);
                await conn.OpenAsync(ct);
                await EnsureAsync(conn, ct);
                var total = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                    $"SELECT COUNT(*) FROM ({Agrupado}) g {filtro}", param, cancellationToken: ct));
                var operadoras = await conn.QueryAsync<string>(new CommandDefinition($"""
                    SELECT DISTINCT LTRIM(RTRIM(Operadora))
                      FROM {Tabela}
                     WHERE NULLIF(LTRIM(RTRIM(Operadora)), N'') IS NOT NULL
                     ORDER BY 1
                    """, cancellationToken: ct));
                var rows = await conn.QueryAsync<ExpedicaoFacLoteRow>(new CommandDefinition($"""
                    SELECT g.Lote, g.Contrato, g.CartaoPostagem, g.Vencimento, g.Operadora,
                           g.DataPostagem, g.TotalGeral, g.Status, g.Arquivos, lista.FileName AS ListaArquivo
                      FROM ({Agrupado}) g
                      OUTER APPLY (
                            SELECT TOP 1 FileName
                              FROM {TabelaLista}
                             WHERE Lote = g.Lote
                             ORDER BY Id DESC
                      ) lista
                      {filtro}
                     ORDER BY g.ImportadoEm DESC, g.Lote
                    OFFSET @off ROWS FETCH NEXT @pageSize ROWS ONLY
                    """, param, cancellationToken: ct));
                return Results.Ok(new { total, page = atual, pageSize = tamanho, rows, operadoras });
            }
            catch (SqlException ex) when (ex.Number is 208 or 4060)
            {
                return Results.Problem(detail: ex.Message, title: "database_error", statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapPost("/api/expedicao/fac-correios/import", async (HttpContext ctx, IConfiguration cfg, CancellationToken ct) =>
        {
            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { message = "Envie o arquivo no formato multipart." });

            var form = await ctx.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { message = "Selecione um arquivo .csv, .txt ou .xlsx." });
            if (file.Length > MaxPlanilhaBytes)
                return Results.BadRequest(new { message = "Arquivo maior que 32 MB." });

            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (ext is not ".txt" and not ".csv" and not ".xlsx")
                return Results.BadRequest(new { message = "Use .csv, .txt ou .xlsx. O .xls antigo precisa ser salvo como .xlsx ou .csv." });

            await using var upload = file.OpenReadStream();
            using var ms = new MemoryStream();
            await upload.CopyToAsync(ms, ct);

            ExpedicaoParsedFile parsed;
            try
            {
                parsed = ExpedicaoArquivoParser.Parse(ms.ToArray(), ExpedicaoProcessoKind.FacCorreios);
            }
            catch (InvalidDataException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }

            var linhas = new List<FacLinha>();
            foreach (var row in parsed.Rows)
            {
                var lote = Clip(row.GetValueOrDefault("Lote"), 40);
                if (string.IsNullOrWhiteSpace(lote))
                    continue;
                var status = Clip(row.GetValueOrDefault("Status"), 40);
                linhas.Add(new FacLinha(
                    lote,
                    Clip(row.GetValueOrDefault("Contrato"), 40),
                    Clip(row.GetValueOrDefault("CartaoPostagem"), 30),
                    DataCelula(row.GetValueOrDefault("Vencimento")),
                    Clip(row.GetValueOrDefault("Operadora"), 80),
                    Clip(row.GetValueOrDefault("ArquivoEntrada"), 260),
                    DataCelula(row.GetValueOrDefault("DataPostagem")),
                    Inteiro(row.GetValueOrDefault("QtdLocal")),
                    Inteiro(row.GetValueOrDefault("QtdEstadual")),
                    Inteiro(row.GetValueOrDefault("QtdNacional")),
                    Inteiro(row.GetValueOrDefault("TotalGeral")),
                    string.IsNullOrWhiteSpace(status) || status.Equals("Importado", StringComparison.OrdinalIgnoreCase)
                        ? "Pendente"
                        : status));
            }

            if (linhas.Count == 0)
                return Results.BadRequest(new { message = "Nenhuma linha com lote encontrada." });

            var importId = Guid.NewGuid();
            var importedAt = DateTime.UtcNow;
            var fileName = Clip(Path.GetFileName(file.FileName), 260) ?? "planilha.csv";
            var importedBy = Clip(ctx.User?.Identity?.Name, 200) ?? "desconhecido";
            var lotes = linhas.Select(x => x.Lote).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

            var table = new DataTable();
            table.Columns.Add("ImportId", typeof(Guid));
            table.Columns.Add("FileName", typeof(string));
            table.Columns.Add("ImportedBy", typeof(string));
            table.Columns.Add("ImportedAt", typeof(DateTime));
            table.Columns.Add("Contrato", typeof(string));
            table.Columns.Add("CartaoPostagem", typeof(string));
            table.Columns.Add("Vencimento", typeof(string));
            table.Columns.Add("Operadora", typeof(string));
            table.Columns.Add("ArquivoEntrada", typeof(string));
            table.Columns.Add("Lote", typeof(string));
            table.Columns.Add("DataPostagem", typeof(string));
            table.Columns.Add("QtdLocal", typeof(int));
            table.Columns.Add("QtdEstadual", typeof(int));
            table.Columns.Add("QtdNacional", typeof(int));
            table.Columns.Add("TotalGeral", typeof(int));
            table.Columns.Add("Status", typeof(string));
            foreach (var linha in linhas)
            {
                table.Rows.Add(
                    importId, fileName, importedBy, importedAt,
                    (object?)linha.Contrato ?? DBNull.Value,
                    (object?)linha.Cartao ?? DBNull.Value,
                    (object?)linha.Vencimento ?? DBNull.Value,
                    (object?)linha.Operadora ?? DBNull.Value,
                    (object?)linha.Arquivo ?? DBNull.Value,
                    linha.Lote,
                    (object?)linha.DataPostagem ?? DBNull.Value,
                    linha.Local, linha.Estadual, linha.Nacional, linha.Total,
                    linha.Status);
            }

            try
            {
                await using var conn = Open(cfg);
                await conn.OpenAsync(ct);
                await EnsureAsync(conn, ct);
                await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
                await conn.ExecuteAsync(new CommandDefinition(
                    $"DELETE FROM {Tabela} WHERE Lote IN @lotes",
                    new { lotes }, tx, cancellationToken: ct));
                using (var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.CheckConstraints, tx)
                {
                    DestinationTableName = Tabela,
                    BatchSize = 500,
                    BulkCopyTimeout = 120
                })
                {
                    foreach (DataColumn column in table.Columns)
                        bulk.ColumnMappings.Add(column.ColumnName, column.ColumnName);
                    await bulk.WriteToServerAsync(table, ct);
                }

                await tx.CommitAsync(ct);
            }
            catch (SqlException ex) when (ex.Number is 208 or 4060)
            {
                return Results.Problem(detail: ex.Message, title: "database_error", statusCode: StatusCodes.Status500InternalServerError);
            }

            return Results.Ok(new
            {
                fileName,
                inserted = linhas.Count,
                skipped = parsed.Skipped + (parsed.Rows.Count - linhas.Count),
                lotes = lotes.Length,
                importedAt
            });
        }).RequireAuthorization();

        app.MapPost("/api/expedicao/fac-correios/lista", async (HttpContext ctx, IConfiguration cfg, CancellationToken ct) =>
        {
            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { message = "Envie a lista em PDF." });

            var form = await ctx.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { message = "Selecione o PDF da lista de postagem." });
            if (file.Length > MaxPdfBytes)
                return Results.BadRequest(new { message = "PDF maior que 20 MB." });
            if (!string.Equals(Path.GetExtension(file.FileName), ".pdf", StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { message = "A lista de postagem precisa ser um PDF." });

            var loteLinha = Clip(form["lote"].ToString(), 40);
            if (string.IsNullOrWhiteSpace(loteLinha))
                return Results.BadRequest(new { message = "Informe o lote da linha." });

            await using var upload = file.OpenReadStream();
            using var ms = new MemoryStream();
            await upload.CopyToAsync(ms, ct);
            var bytes = ms.ToArray();
            if (bytes.Length < 5 || bytes[0] != 0x25 || bytes[1] != 0x50 || bytes[2] != 0x44 || bytes[3] != 0x46)
                return Results.BadRequest(new { message = "O arquivo enviado não é um PDF." });

            ListaIdentificada lida;
            try
            {
                lida = LerLista(file.FileName, bytes);
            }
            catch (InvalidDataException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }

            if (lida.Lote is null || lida.Data is null)
            {
                return Results.BadRequest(new
                {
                    message = "Não identifiquei o lote e a data de postagem no nome ou dentro da lista. Exemplo de nome: 04625 - 14102026."
                });
            }

            if (!MesmoLote(loteLinha, lida.Lote))
            {
                return Results.BadRequest(new
                {
                    message = $"Esta lista é do lote {lida.Lote}, postagem {lida.Data}. A linha selecionada é {loteLinha}."
                });
            }

            var data = lida.Data;
            var lote = loteLinha;

            try
            {
                await using var conn = Open(cfg);
                await conn.OpenAsync(ct);
                await EnsureAsync(conn, ct);
                var existe = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                    $"SELECT COUNT(*) FROM {Tabela} WHERE Lote = @lote",
                    new { lote }, cancellationToken: ct));
                if (existe == 0)
                    return Results.BadRequest(new { message = "Importe a planilha desse lote antes de anexar a lista." });

                var fileName = Clip(Path.GetFileName(file.FileName), 260) ?? "lista.pdf";
                var seguro = Regex.Replace(lote, @"[^\w\-]+", "_");
                var path = "EXPEDICAO/FAC/" + seguro + "/" + Guid.NewGuid().ToString("N") + ".pdf";
                await GravarPdfAsync(cfg, path, bytes, ct);
                var importedBy = Clip(ctx.User?.Identity?.Name, 200) ?? "desconhecido";
                await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
                await conn.ExecuteAsync(new CommandDefinition(
                    $"DELETE FROM {TabelaLista} WHERE Lote = @lote",
                    new { lote }, tx, cancellationToken: ct));
                await conn.ExecuteAsync(new CommandDefinition($"""
                    INSERT INTO {TabelaLista} (Lote, FileName, BlobPath, DataPostagem, ImportedBy, ImportedAt)
                    VALUES (@lote, @fileName, @path, @data, @importedBy, SYSUTCDATETIME())
                    """, new { lote, fileName, path, data, importedBy }, tx, cancellationToken: ct));
                await conn.ExecuteAsync(new CommandDefinition(
                    $"UPDATE {Tabela} SET DataPostagem = @data WHERE Lote = @lote",
                    new { lote, data }, tx, cancellationToken: ct));
                await tx.CommitAsync(ct);
                return Results.Ok(new { lote, fileName, dataPostagem = data });
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status500InternalServerError);
            }
            catch (SqlException ex) when (ex.Number is 208 or 4060)
            {
                return Results.Problem(detail: ex.Message, title: "database_error", statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapGet("/api/expedicao/fac-correios/detalhe", async (string lote, IConfiguration cfg, CancellationToken ct) =>
        {
            var chave = Clip(lote, 40);
            if (string.IsNullOrWhiteSpace(chave))
                return Results.BadRequest(new { message = "Informe o lote." });
            try
            {
                await using var conn = Open(cfg);
                await conn.OpenAsync(ct);
                await EnsureAsync(conn, ct);
                var rows = (await conn.QueryAsync<ExpedicaoFacLinhaRow>(new CommandDefinition($"""
                    SELECT Id, Contrato, CartaoPostagem, Vencimento, Operadora, ArquivoEntrada, Lote,
                           DataPostagem, QtdLocal, QtdEstadual, QtdNacional, TotalGeral, Status, MotivoCancelamento
                      FROM {Tabela}
                     WHERE Lote = @lote
                     ORDER BY ArquivoEntrada, Id
                    """, new { lote = chave }, cancellationToken: ct))).ToList();
                return Results.Ok(new { lote = chave, rows });
            }
            catch (SqlException ex) when (ex.Number is 208 or 4060)
            {
                return Results.Problem(detail: ex.Message, title: "database_error", statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapGet("/api/expedicao/fac-correios/lista", async (string lote, IConfiguration cfg, CancellationToken ct) =>
        {
            var chave = Clip(lote, 40);
            if (string.IsNullOrWhiteSpace(chave))
                return Results.BadRequest(new { message = "Informe o lote." });
            try
            {
                await using var conn = Open(cfg);
                await conn.OpenAsync(ct);
                await EnsureAsync(conn, ct);
                var row = await conn.QueryFirstOrDefaultAsync<FacListaArquivo>(new CommandDefinition($"""
                    SELECT TOP 1 FileName, BlobPath
                      FROM {TabelaLista}
                     WHERE Lote = @lote
                     ORDER BY Id DESC
                    """, new { lote = chave }, cancellationToken: ct));
                if (string.IsNullOrWhiteSpace(row?.BlobPath))
                    return Results.NotFound();

                var container = Container(cfg);
                var blob = container.GetBlobClient(row.BlobPath);
                if (!await blob.ExistsAsync(ct))
                    return Results.NotFound();
                var download = await blob.DownloadStreamingAsync(cancellationToken: ct);
                return Results.File(download.Value.Content, "application/pdf", row.FileName);
            }
            catch (SqlException ex) when (ex.Number is 208 or 4060)
            {
                return Results.Problem(detail: ex.Message, title: "database_error", statusCode: StatusCodes.Status500InternalServerError);
            }
        }).RequireAuthorization();

        app.MapPost("/api/expedicao/fac-correios/conferir", Status("Conferido", somenteGlobal: false)).RequireAuthorization();
        app.MapPost("/api/expedicao/fac-correios/cancelar", Status("Cancelado", somenteGlobal: true)).RequireAuthorization();
    }

    private const string Agrupado = """
        SELECT Lote,
               MAX(Contrato) AS Contrato,
               MAX(CartaoPostagem) AS CartaoPostagem,
               MAX(Vencimento) AS Vencimento,
               MAX(Operadora) AS Operadora,
               MAX(DataPostagem) AS DataPostagem,
               SUM(TotalGeral) AS TotalGeral,
               MAX(Status) AS Status,
               COUNT(*) AS Arquivos,
               MAX(ImportedAt) AS ImportadoEm
          FROM dbo.ExpedicaoFacCorreios
         GROUP BY Lote
        """;

    private static Func<ExpedicaoFacStatusPedido, ClaimsPrincipal, IConfiguration, CancellationToken, Task<IResult>> Status(
        string status,
        bool somenteGlobal)
    {
        return async (pedido, user, cfg, ct) =>
        {
            if (somenteGlobal && !EhGlobal(user))
                return Results.Json(new { message = "Cancelamento disponível apenas para usuário Global." }, statusCode: StatusCodes.Status403Forbidden);

            var lote = Clip(pedido.Lote, 40);
            if (string.IsNullOrWhiteSpace(lote))
                return Results.BadRequest(new { message = "Informe o lote." });

            var motivo = Clip(pedido.Motivo, 500);
            if (somenteGlobal && string.IsNullOrWhiteSpace(motivo))
                return Results.BadRequest(new { message = "Informe o motivo do cancelamento." });

            try
            {
                await using var conn = Open(cfg);
                await conn.OpenAsync(ct);
                await EnsureAsync(conn, ct);
                var afetadas = await conn.ExecuteAsync(new CommandDefinition(
                    somenteGlobal
                        ? $"UPDATE {Tabela} SET Status = @status, MotivoCancelamento = @motivo WHERE Lote = @lote"
                        : $"UPDATE {Tabela} SET Status = @status, MotivoCancelamento = NULL WHERE Lote = @lote",
                    new { status, lote, motivo }, cancellationToken: ct));
                if (afetadas == 0)
                    return Results.NotFound(new { message = "Lote não encontrado." });
                return Results.Ok(new { lote, status });
            }
            catch (SqlException ex) when (ex.Number is 208 or 4060)
            {
                return Results.Problem(detail: ex.Message, title: "database_error", statusCode: StatusCodes.Status500InternalServerError);
            }
        };
    }

    private static string Filtro(string? q, string? operadora, DynamicParameters param)
    {
        var partes = new List<string>();
        if (!string.IsNullOrWhiteSpace(q))
        {
            var texto = q.Trim();
            if (texto.Equals("sem data", StringComparison.OrdinalIgnoreCase)
                || texto.Equals("sem postagem", StringComparison.OrdinalIgnoreCase))
            {
                partes.Add("(g.DataPostagem IS NULL OR LTRIM(RTRIM(g.DataPostagem)) = N'')");
            }
            else
            {
                param.Add("like", "%" + texto
                    .Replace("[", "[[]", StringComparison.Ordinal)
                    .Replace("%", "[%]", StringComparison.Ordinal)
                    .Replace("_", "[_]", StringComparison.Ordinal) + "%");
                partes.Add("""
                    (
                        g.Lote COLLATE Latin1_General_CI_AI LIKE @like
                        OR g.Contrato COLLATE Latin1_General_CI_AI LIKE @like
                        OR g.Operadora COLLATE Latin1_General_CI_AI LIKE @like
                        OR g.CartaoPostagem COLLATE Latin1_General_CI_AI LIKE @like
                        OR g.Vencimento COLLATE Latin1_General_CI_AI LIKE @like
                        OR g.DataPostagem COLLATE Latin1_General_CI_AI LIKE @like
                        OR g.Status COLLATE Latin1_General_CI_AI LIKE @like
                    )
                    """);
            }
        }

        if (!string.IsNullOrWhiteSpace(operadora))
        {
            param.Add("operadora", operadora.Trim());
            partes.Add("g.Operadora = @operadora");
        }

        return partes.Count == 0 ? "" : " WHERE " + string.Join(" AND ", partes);
    }

    private readonly record struct ListaIdentificada(string? Lote, string? Data);

    private static ListaIdentificada LerLista(string fileName, byte[] pdf)
    {
        var nome = LerNomeLista(fileName);
        var texto = ExtrairTextoPdf(pdf);
        var interno = LerTextoLista(texto);
        if (nome.Lote is not null && interno.Lote is not null && !MesmoLote(nome.Lote, interno.Lote))
            throw new InvalidDataException($"O nome do arquivo indica o lote {nome.Lote} e o conteúdo indica {interno.Lote}.");
        if (nome.Data is not null && interno.Data is not null && !string.Equals(nome.Data, interno.Data, StringComparison.Ordinal))
            throw new InvalidDataException($"O nome do arquivo indica a postagem {nome.Data} e o conteúdo indica {interno.Data}.");

        return new ListaIdentificada(nome.Lote ?? interno.Lote, nome.Data ?? interno.Data);
    }

    private static ListaIdentificada LerNomeLista(string fileName)
    {
        var nome = Path.GetFileNameWithoutExtension(fileName);
        var separado = Regex.Match(nome, @"(\d{4,6})\s*[-_]\s*(\d{2})(\d{2})(20\d{2})");
        if (separado.Success && DataValida(separado.Groups[2].Value, separado.Groups[3].Value, separado.Groups[4].Value))
        {
            return new ListaIdentificada(
                separado.Groups[1].Value + "/" + separado.Groups[4].Value,
                separado.Groups[2].Value + "/" + separado.Groups[3].Value + "/" + separado.Groups[4].Value);
        }

        var junto = Regex.Match(nome, @"(\d{4,6})\s*/\s*(20\d{2})");
        if (junto.Success)
        {
            var data = Regex.Match(nome, @"\b(\d{2})/(\d{2})/(20\d{2})\b");
            var dataTexto = data.Success && DataValida(data.Groups[1].Value, data.Groups[2].Value, data.Groups[3].Value)
                ? data.Groups[1].Value + "/" + data.Groups[2].Value + "/" + data.Groups[3].Value
                : null;
            return new ListaIdentificada(junto.Groups[1].Value + "/" + junto.Groups[2].Value, dataTexto);
        }

        return default;
    }

    private static ListaIdentificada LerTextoLista(string texto)
    {
        if (string.IsNullOrWhiteSpace(texto))
            return default;

        var lote = Regex.Match(texto, @"LOTE[S]?(?:\(S\))?\s*:?\s*(\d{3,6})\s*/\s*(20\d{2})", RegexOptions.IgnoreCase);
        if (!lote.Success)
            lote = Regex.Match(texto, @"(\d{4,6})\s*/\s*(20\d{2})");

        string? dataTexto = null;
        var datas = Regex.Matches(texto, @"\b(\d{2})/(\d{2})/(20\d{2})\b");
        var postagem = texto.IndexOf("DATA DE POSTAGEM", StringComparison.OrdinalIgnoreCase);
        Match? escolhida = null;
        var distancia = int.MaxValue;
        foreach (Match data in datas)
        {
            if (!DataValida(data.Groups[1].Value, data.Groups[2].Value, data.Groups[3].Value))
                continue;
            if (postagem < 0)
            {
                escolhida ??= data;
                continue;
            }

            var atual = Math.Abs(data.Index - postagem);
            if (atual < distancia)
            {
                distancia = atual;
                escolhida = data;
            }
        }

        if (escolhida is not null)
            dataTexto = escolhida.Groups[1].Value + "/" + escolhida.Groups[2].Value + "/" + escolhida.Groups[3].Value;

        var loteTexto = lote.Success ? lote.Groups[1].Value + "/" + lote.Groups[2].Value : null;
        return new ListaIdentificada(loteTexto, dataTexto);
    }

    private static string ExtrairTextoPdf(byte[] pdf)
    {
        var sb = new StringBuilder();
        var inicio = Encoding.ASCII.GetBytes("\nstream\n");
        var fim = Encoding.ASCII.GetBytes("\nendstream");
        var pos = 0;
        while (true)
        {
            var at = Indice(pdf, inicio, pos);
            if (at < 0)
                break;
            var start = at + inicio.Length;
            var end = Indice(pdf, fim, start);
            if (end < 0)
                break;
            var slice = new byte[end - start];
            Buffer.BlockCopy(pdf, start, slice, 0, slice.Length);
            var texto = Inflar(slice);
            if (!string.IsNullOrEmpty(texto))
            {
                foreach (Match item in Regex.Matches(texto, @"\(((?:\\.|[^\\)])*)\)"))
                    sb.Append(PdfString(item.Groups[1].Value));
            }

            pos = end + fim.Length;
        }

        return sb.ToString();
    }

    private static string? Inflar(byte[] slice)
    {
        if (slice.Length < 6)
            return null;
        try
        {
            using var input = new MemoryStream(slice, 2, slice.Length - 6, writable: false);
            using var deflate = new System.IO.Compression.DeflateStream(input, System.IO.Compression.CompressionMode.Decompress);
            using var output = new MemoryStream();
            deflate.CopyTo(output);
            var texto = Encoding.Latin1.GetString(output.ToArray());
            return texto.Contains("Tj", StringComparison.Ordinal) || texto.Contains("TJ", StringComparison.Ordinal)
                ? texto
                : null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static int Indice(byte[] hay, byte[] needle, int from)
    {
        for (var i = Math.Max(0, from); i <= hay.Length - needle.Length; i++)
        {
            var ok = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (hay[i + j] != needle[j])
                {
                    ok = false;
                    break;
                }
            }

            if (ok)
                return i;
        }

        return -1;
    }

    private static string PdfString(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] != '\\' || i + 1 >= raw.Length)
            {
                sb.Append(raw[i]);
                continue;
            }

            var next = raw[++i];
            if (next is '(' or ')' or '\\')
                sb.Append(next);
            else if (next == 'n')
                sb.Append('\n');
            else if (next is >= '0' and <= '7')
            {
                var octal = next - '0';
                for (var k = 0; k < 2 && i + 1 < raw.Length && raw[i + 1] is >= '0' and <= '7'; k++)
                    octal = (octal << 3) + (raw[++i] - '0');
                sb.Append((char)octal);
            }
            else
            {
                sb.Append(next);
            }
        }

        return sb.ToString();
    }

    private static bool DataValida(string dia, string mes, string ano)
    {
        return int.TryParse(dia, out var d)
            && int.TryParse(mes, out var m)
            && int.TryParse(ano, out var y)
            && d is >= 1 and <= 31
            && m is >= 1 and <= 12
            && y is >= 2000 and <= 2100
            && d <= DateTime.DaysInMonth(y, m);
    }

    private static bool MesmoLote(string lote, string outro)
    {
        var a = lote.Split('/');
        var b = outro.Split('/');
        if (a.Length < 2 || b.Length < 2)
            return lote.Equals(outro, StringComparison.OrdinalIgnoreCase);
        return a[1].Trim() == b[1].Trim()
            && a[0].Trim().TrimStart('0') == b[0].Trim().TrimStart('0');
    }

    private static bool EhGlobal(ClaimsPrincipal user)
    {
        var nivel = user.FindFirst("nivel")?.Value;
        return nivel == "0" || user.IsInRole("admin");
    }

    private static async Task EnsureAsync(SqlConnection conn, CancellationToken ct)
    {
        if (Volatile.Read(ref _schemaReady) == 1)
            return;

        const string linhas = """
            IF OBJECT_ID(N'dbo.ExpedicaoFacCorreios', N'U') IS NULL
            CREATE TABLE dbo.ExpedicaoFacCorreios (
                Id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ExpedicaoFacCorreios PRIMARY KEY,
                ImportId UNIQUEIDENTIFIER NOT NULL,
                FileName NVARCHAR(260) NOT NULL,
                ImportedBy NVARCHAR(200) NOT NULL,
                ImportedAt DATETIME2(0) NOT NULL,
                Contrato NVARCHAR(40) NULL,
                CartaoPostagem NVARCHAR(30) NULL,
                Vencimento NVARCHAR(20) NULL,
                Operadora NVARCHAR(80) NULL,
                ArquivoEntrada NVARCHAR(260) NULL,
                Lote NVARCHAR(40) NOT NULL,
                DataPostagem NVARCHAR(20) NULL,
                QtdLocal INT NOT NULL CONSTRAINT DF_ExpedicaoFac_Local DEFAULT 0,
                QtdEstadual INT NOT NULL CONSTRAINT DF_ExpedicaoFac_Estadual DEFAULT 0,
                QtdNacional INT NOT NULL CONSTRAINT DF_ExpedicaoFac_Nacional DEFAULT 0,
                TotalGeral INT NOT NULL CONSTRAINT DF_ExpedicaoFac_Total DEFAULT 0,
                Status NVARCHAR(40) NULL,
                MotivoCancelamento NVARCHAR(500) NULL
            );
            """;
        const string motivo = """
            IF COL_LENGTH(N'dbo.ExpedicaoFacCorreios', N'MotivoCancelamento') IS NULL
                ALTER TABLE dbo.ExpedicaoFacCorreios ADD MotivoCancelamento NVARCHAR(500) NULL;
            """;
        const string pendente = """
            UPDATE dbo.ExpedicaoFacCorreios
               SET Status = N'Pendente'
             WHERE Status = N'Importado';
            """;
        const string indice = """
            IF NOT EXISTS (
                SELECT 1 FROM sys.indexes
                 WHERE name = N'IX_ExpedicaoFacCorreios_Lote'
                   AND object_id = OBJECT_ID(N'dbo.ExpedicaoFacCorreios'))
            CREATE INDEX IX_ExpedicaoFacCorreios_Lote ON dbo.ExpedicaoFacCorreios(Lote);
            """;
        const string listas = """
            IF OBJECT_ID(N'dbo.ExpedicaoFacCorreiosLista', N'U') IS NULL
            CREATE TABLE dbo.ExpedicaoFacCorreiosLista (
                Id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ExpedicaoFacCorreiosLista PRIMARY KEY,
                Lote NVARCHAR(40) NOT NULL,
                FileName NVARCHAR(260) NOT NULL,
                BlobPath NVARCHAR(400) NOT NULL,
                DataPostagem NVARCHAR(20) NULL,
                ImportedBy NVARCHAR(200) NOT NULL,
                ImportedAt DATETIME2(0) NOT NULL
            );
            """;
        await conn.ExecuteAsync(new CommandDefinition(linhas, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition(motivo, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition(pendente, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition(indice, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition(listas, cancellationToken: ct));
        Volatile.Write(ref _schemaReady, 1);
    }

    private static async Task GravarPdfAsync(IConfiguration cfg, string path, byte[] pdf, CancellationToken ct)
    {
        var blob = Container(cfg).GetBlobClient(path);
        await blob.UploadAsync(new BinaryData(pdf), new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders { ContentType = "application/pdf" }
        }, ct);
    }

    private static BlobContainerClient Container(IConfiguration cfg)
    {
        var conn = cfg["AzureStorage:ConnectionString"];
        var container = cfg["AzureStorage:Container"];
        if (string.IsNullOrWhiteSpace(conn) || string.IsNullOrWhiteSpace(container))
            throw new InvalidOperationException("Azure Storage nao configurado.");
        return new BlobContainerClient(conn, container);
    }

    private static SqlConnection Open(IConfiguration cfg)
    {
        var cs = cfg.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(cs))
            throw new InvalidOperationException("DefaultConnection nao configurada.");
        return new SqlConnection(cs);
    }

    private static string? DataCelula(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var texto = raw.Trim();
        if (Regex.IsMatch(texto, @"^\d{2}/\d{2}/\d{4}$"))
            return texto;
        if (Regex.IsMatch(texto, @"^\d{4}-\d{2}-\d{2}$"))
        {
            var partes = texto.Split('-');
            return $"{partes[2]}/{partes[1]}/{partes[0]}";
        }

        if (double.TryParse(texto, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial)
            && serial is > 20000 and < 80000)
            return DateTime.FromOADate(serial).ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

        return texto.Length <= 20 ? texto : texto[..20];
    }

    private static int Inteiro(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return 0;
        var texto = raw.Trim().Replace(".", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal);
        var virgula = texto.IndexOf(',');
        if (virgula >= 0)
            texto = texto[..virgula];
        return int.TryParse(texto, NumberStyles.Integer, CultureInfo.InvariantCulture, out var valor) ? valor : 0;
    }

    private static string? Clip(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    private sealed class FacListaArquivo
    {
        public string FileName { get; set; } = "";
        public string BlobPath { get; set; } = "";
    }

    private sealed record FacLinha(
        string Lote,
        string? Contrato,
        string? Cartao,
        string? Vencimento,
        string? Operadora,
        string? Arquivo,
        string? DataPostagem,
        int Local,
        int Estadual,
        int Nacional,
        int Total,
        string Status);
}
