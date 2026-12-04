using System.Globalization;
using System.Text;
using Dapper;
using Microsoft.Data.SqlClient;
using SendDoc.Api.Services.Expedicao;

namespace SendDoc.Api;

public sealed class RetornoNotificacaoArquivoRow
{
    public Guid ImportId { get; set; }
    public long Codigo { get; set; }
    public string Arquivo { get; set; } = "";
    public DateTime ImportadoEm { get; set; }
    public int Registros { get; set; }
    public DateTime AtualizadoEm { get; set; }
    public int Entregue { get; set; }
    public int Devolvido { get; set; }
    public int Pendente { get; set; }
    public int? DiasCorridos { get; set; }
    public string Situacao { get; set; } = "";
}

public sealed class RetornoNotificacaoItemRow
{
    public long Id { get; set; }
    public string Notificacao { get; set; } = "";
    public string? Nome { get; set; }
    public string? Cidade { get; set; }
    public string? Uf { get; set; }
    public string? Ar { get; set; }
    public string? Filial { get; set; }
    public string? StatusAr { get; set; }
    public string? MotivoDevolucao { get; set; }
    public string? NomeArquivo { get; set; }
    public string? CaminhoArquivo { get; set; }
    public string? Erro { get; set; }
    public DateTime? ImagemBaixadaEm { get; set; }
    public DateTime? DataArquivo { get; set; }
}

public sealed class RetornoNotificacaoExportRow
{
    public string Notificacao { get; set; } = "";
    public string? NumeroCarteira { get; set; }
    public string? Nome { get; set; }
    public string? Endereco { get; set; }
    public string? Bairro { get; set; }
    public string? Cidade { get; set; }
    public string? Uf { get; set; }
    public string? Cep { get; set; }
    public string? Ar { get; set; }
    public string? Filial { get; set; }
    public string? StatusAr { get; set; }
    public string? MotivoDevolucao { get; set; }
    public string? NomeArquivo { get; set; }
    public string? CaminhoArquivo { get; set; }
    public string? Erro { get; set; }
}

public static class ExpedicaoRetornoNotificacaoEndpoints
{
    private const long MaxUploadBytes = 32_000_000;

    public static void MapExpedicaoRetornoNotificacaoEndpoints(this WebApplication app)
    {
        app.MapGet("/api/expedicao/retorno-notificacao/arquivos", async (HttpContext ctx, IConfiguration cfg, CancellationToken ct) =>
        {
            var page = ParseInt(ctx.Request.Query["page"], 1);
            var pageSize = Math.Clamp(ParseInt(ctx.Request.Query["pageSize"], 50), 1, 100);
            await using var conn = await OpenAsync(cfg, ct);
            var total = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(DISTINCT ImportId) FROM dbo.ExpedicaoRetornoNotificacao", cancellationToken: ct));
            var rows = await conn.QueryAsync<RetornoNotificacaoArquivoRow>(new CommandDefinition("""
                SELECT g.ImportId, g.Codigo, g.Arquivo, g.ImportadoEm, g.Registros, g.AtualizadoEm,
                       g.Entregue, g.Devolvido, g.Pendente, g.DiasCorridos,
                       CASE
                           WHEN g.SemConsulta > 0 THEN N'PROCESSANDO'
                           WHEN g.Pendente > 0 THEN N'PENDENTE'
                           WHEN g.Entregue = g.Registros THEN N'ENTREGUE'
                           WHEN g.Devolvido = g.Registros THEN N'DEVOLVIDO'
                           ELSE N'CONCLUÍDO'
                       END AS Situacao
                  FROM (
                        SELECT ImportId,
                               MIN(Id) AS Codigo,
                               MAX(FileName) AS Arquivo,
                               MIN(ImportedAt) AS ImportadoEm,
                               COUNT(*) AS Registros,
                               MAX(COALESCE(ImagemBaixadaEm, ConsultadoEm, ImportedAt)) AS AtualizadoEm,
                               SUM(CASE WHEN StatusAr = N'Entregue' THEN 1 ELSE 0 END) AS Entregue,
                               SUM(CASE WHEN StatusAr IN (N'Devolvido', N'Devolvido ao Remetente', N'Destruído', N'Objeto Extraviado') THEN 1 ELSE 0 END) AS Devolvido,
                               SUM(CASE WHEN Ar LIKE '[A-Z][A-Z][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][A-Z][A-Z]'
                                             AND ImagemBaixadaEm IS NULL
                                             AND ISNULL(StatusAr, N'') <> N'Objeto não pertence ao CNPJ consultado'
                                        THEN 1 ELSE 0 END) AS Pendente,
                               SUM(CASE WHEN Ar LIKE '[A-Z][A-Z][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][A-Z][A-Z]'
                                             AND StatusAr IS NULL
                                        THEN 1 ELSE 0 END) AS SemConsulta,
                               MAX(CASE WHEN ImagemBaixadaEm IS NOT NULL AND DataArquivo IS NOT NULL
                                        THEN DATEDIFF(day, DataArquivo, CONVERT(date, ImagemBaixadaEm)) END) AS DiasCorridos
                          FROM dbo.ExpedicaoRetornoNotificacao
                         GROUP BY ImportId
                       ) g
                 ORDER BY g.ImportadoEm DESC, g.Codigo DESC
                 OFFSET @off ROWS FETCH NEXT @pageSize ROWS ONLY
                """, new { off = (page - 1) * pageSize, pageSize }, cancellationToken: ct));
            return Results.Ok(new { total, page, pageSize, rows });
        }).RequireAuthorization();

        app.MapGet("/api/expedicao/retorno-notificacao/arquivos/{importId:guid}", async (Guid importId, HttpContext ctx, IConfiguration cfg, CancellationToken ct) =>
        {
            var tipo = (ctx.Request.Query["tipo"].ToString() ?? "").Trim().ToLowerInvariant();
            var page = ParseInt(ctx.Request.Query["page"], 1);
            var pageSize = Math.Clamp(ParseInt(ctx.Request.Query["pageSize"], 50), 1, 100);
            await using var conn = await OpenAsync(cfg, ct);
            var filtro = FiltroTipo(tipo);
            var total = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM dbo.ExpedicaoRetornoNotificacao WHERE ImportId = @importId" + filtro,
                new { importId }, cancellationToken: ct));
            var rows = await conn.QueryAsync<RetornoNotificacaoItemRow>(new CommandDefinition("""
                SELECT Id, Notificacao, Nome, Cidade, Uf, Ar, Filial, StatusAr, MotivoDevolucao,
                       NomeArquivo, CaminhoArquivo, Erro, ImagemBaixadaEm, DataArquivo
                  FROM dbo.ExpedicaoRetornoNotificacao
                 WHERE ImportId = @importId
                """ + filtro + """
                 ORDER BY Id
                 OFFSET @off ROWS FETCH NEXT @pageSize ROWS ONLY
                """, new { importId, off = (page - 1) * pageSize, pageSize }, cancellationToken: ct));
            return Results.Ok(new { total, page, pageSize, rows });
        }).RequireAuthorization();

        app.MapGet("/api/expedicao/retorno-notificacao/arquivos/{importId:guid}/export", async (Guid importId, HttpContext ctx, IConfiguration cfg, CancellationToken ct) =>
        {
            var tipo = (ctx.Request.Query["tipo"].ToString() ?? "").Trim().ToLowerInvariant();
            await using var conn = await OpenAsync(cfg, ct);
            var rows = await conn.QueryAsync<RetornoNotificacaoExportRow>(new CommandDefinition("""
                SELECT Notificacao, NumeroCarteira, Nome, Endereco, Bairro, Cidade, Uf, Cep, Ar, Filial,
                       StatusAr, MotivoDevolucao, NomeArquivo, CaminhoArquivo, Erro
                  FROM dbo.ExpedicaoRetornoNotificacao
                 WHERE ImportId = @importId
                """ + FiltroTipo(tipo) + """
                 ORDER BY Id
                """, new { importId }, cancellationToken: ct));
            var csv = new StringBuilder();
            csv.AppendLine("Notificação;Carteira;Nome;Endereço;Bairro;Cidade;UF;CEP;AR;Filial;Status;Motivo;Arquivo gerado;Pasta;Erro");
            foreach (var row in rows)
            {
                csv.Append(Csv(row.Notificacao)).Append(';')
                    .Append(Csv(row.NumeroCarteira)).Append(';')
                    .Append(Csv(row.Nome)).Append(';')
                    .Append(Csv(row.Endereco)).Append(';')
                    .Append(Csv(row.Bairro)).Append(';')
                    .Append(Csv(row.Cidade)).Append(';')
                    .Append(Csv(row.Uf)).Append(';')
                    .Append(Csv(row.Cep)).Append(';')
                    .Append(Csv(row.Ar)).Append(';')
                    .Append(Csv(row.Filial)).Append(';')
                    .Append(Csv(row.StatusAr)).Append(';')
                    .Append(Csv(row.MotivoDevolucao)).Append(';')
                    .Append(Csv(row.NomeArquivo)).Append(';')
                    .Append(Csv(row.CaminhoArquivo)).Append(';')
                    .Append(Csv(row.Erro)).AppendLine();
            }

            var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
            return Results.File(bytes, "text/csv", "retorno-notificacao.csv");
        }).RequireAuthorization();

        app.MapPost("/api/expedicao/retorno-notificacao/import", async (HttpContext ctx, IConfiguration cfg, CancellationToken ct) =>
        {
            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { message = "Envie o arquivo no formato multipart." });
            var form = await ctx.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { message = "Selecione um arquivo .csv, .txt ou .xlsx." });
            if (file.Length > MaxUploadBytes)
                return Results.BadRequest(new { message = "Arquivo maior que 32 MB." });
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (ext is not ".txt" and not ".csv" and not ".xlsx")
                return Results.BadRequest(new { message = "Use .csv, .txt ou .xlsx." });

            using var ms = new MemoryStream();
            await file.CopyToAsync(ms, ct);
            ExpedicaoParsedFile parsed;
            try
            {
                parsed = ExpedicaoArquivoParser.Parse(ms.ToArray(), ExpedicaoProcessoKind.RetornoNotificacao);
            }
            catch (InvalidDataException ex)
            {
                return Results.BadRequest(new { message = ex.Message });
            }

            await using var conn = await OpenAsync(cfg, ct);
            var existentes = (await conn.QueryAsync<string>(new CommandDefinition(
                "SELECT Ar FROM dbo.ExpedicaoRetornoNotificacao WHERE Ar IS NOT NULL AND LEN(Ar) = 13",
                cancellationToken: ct))).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var importId = Guid.NewGuid();
            var importedBy = ctx.User?.Identity?.Name ?? "desconhecido";
            var inserted = 0;
            var duplicados = 0;
            foreach (var row in parsed.Rows)
            {
                var notificacao = Digitos(row.GetValueOrDefault("Notificacao"));
                if (notificacao.Length == 0)
                    continue;
                var ar = (row.GetValueOrDefault("Ar") ?? "").Trim().ToUpperInvariant();
                if (ar.Length == 13)
                {
                    if (!existentes.Add(ar))
                    {
                        duplicados++;
                        continue;
                    }
                }
                else if (ar.Length == 0)
                {
                    ar = "";
                }

                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO dbo.ExpedicaoRetornoNotificacao (
                        ImportId, FileName, ImportedBy, ImportedAt,
                        SituacaoPlanilha, DataSituacao, ArquivoOrigem, DataArquivo,
                        Notificacao, NumeroCarteira, Nome, Endereco, Bairro, Cidade, Uf, Cep, Ar, ArCorreios, Filial)
                    VALUES (
                        @importId, @fileName, @importedBy, SYSUTCDATETIME(),
                        @situacao, @dataSituacao, @arquivoOrigem, @dataArquivo,
                        @notificacao, @carteira, @nome, @endereco, @bairro, @cidade, @uf, @cep, @ar, @arCorreios, @filial)
                    """, new
                {
                    importId,
                    fileName = Path.GetFileName(file.FileName),
                    importedBy,
                    situacao = Clip(row.GetValueOrDefault("SituacaoPlanilha"), 40),
                    dataSituacao = DataTexto(row.GetValueOrDefault("DataSituacao")),
                    arquivoOrigem = Clip(row.GetValueOrDefault("ArquivoOrigem"), 80),
                    dataArquivo = DataIso(row.GetValueOrDefault("DataArquivo")),
                    notificacao,
                    carteira = Clip(row.GetValueOrDefault("NumeroCarteira"), 40),
                    nome = Clip(row.GetValueOrDefault("Nome"), 200),
                    endereco = Clip(row.GetValueOrDefault("Endereco"), 300),
                    bairro = Clip(row.GetValueOrDefault("Bairro"), 160),
                    cidade = Clip(row.GetValueOrDefault("Cidade"), 120),
                    uf = Clip(row.GetValueOrDefault("Uf"), 8),
                    cep = Clip(row.GetValueOrDefault("Cep"), 20),
                    ar = ar.Length == 0 ? null : Clip(ar, 20),
                    arCorreios = ar.Length == 13 ? ar : null,
                    filial = Clip(row.GetValueOrDefault("Filial"), 20)
                }, cancellationToken: ct));
                inserted++;
            }

            return Results.Ok(new { inserted, duplicados, skipped = parsed.Skipped, fileName = Path.GetFileName(file.FileName), importId });
        }).RequireAuthorization();

        app.MapPost("/api/expedicao/retorno-notificacao/baixar", async (IConfiguration cfg, CancellationToken ct) =>
        {
            var lote = await ExpedicaoRetornoNotificacaoBaixa.ExecutarAsync(cfg, ct);
            return Results.Ok(lote);
        }).RequireAuthorization();
    }

    private static string FiltroTipo(string tipo)
    {
        return tipo switch
        {
            "entregue" => " AND StatusAr = N'Entregue'",
            "devolvido" => " AND StatusAr IN (N'Devolvido', N'Devolvido ao Remetente', N'Destruído', N'Objeto Extraviado')",
            "pendente" => """
                 AND Ar LIKE '[A-Z][A-Z][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][A-Z][A-Z]'
                 AND ImagemBaixadaEm IS NULL
                 AND ISNULL(StatusAr, N'') <> N'Objeto não pertence ao CNPJ consultado'
                """,
            _ => ""
        };
    }

    private static async Task<SqlConnection> OpenAsync(IConfiguration cfg, CancellationToken ct)
    {
        var cs = cfg.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(cs))
            throw new InvalidOperationException("DefaultConnection nao configurada.");
        var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await ExpedicaoRetornoNotificacaoBaixa.EnsureAsync(conn, ct);
        return conn;
    }

    private static int ParseInt(string? texto, int padrao)
    {
        return int.TryParse(texto, out var valor) && valor > 0 ? valor : padrao;
    }

    private static string Digitos(string? valor)
    {
        if (string.IsNullOrWhiteSpace(valor))
            return "";
        var sb = new StringBuilder();
        foreach (var ch in valor)
        {
            if (char.IsDigit(ch))
                sb.Append(ch);
        }

        return sb.ToString();
    }

    private static string? DataTexto(string? valor)
    {
        var data = Data(valor);
        return data?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? Clip(valor, 20);
    }

    private static DateTime? DataIso(string? valor)
    {
        return Data(valor)?.Date;
    }

    private static DateTime? Data(string? valor)
    {
        if (string.IsNullOrWhiteSpace(valor))
            return null;
        var texto = valor.Trim();
        if (double.TryParse(texto, NumberStyles.Any, CultureInfo.InvariantCulture, out var serial)
            && serial is > 20000 and < 80000)
            return DateTime.FromOADate(serial);
        if (DateTime.TryParse(texto, new CultureInfo("pt-BR"), DateTimeStyles.None, out var br))
            return br;
        if (DateTime.TryParse(texto, CultureInfo.InvariantCulture, DateTimeStyles.None, out var iso))
            return iso;
        return null;
    }

    private static string? Clip(string? valor, int max)
    {
        if (string.IsNullOrWhiteSpace(valor))
            return null;
        var texto = valor.Trim();
        return texto.Length <= max ? texto : texto[..max];
    }

    private static string Csv(string? valor)
    {
        var texto = valor ?? "";
        if (texto.Contains(';') || texto.Contains('"') || texto.Contains('\n'))
            return "\"" + texto.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        return texto;
    }
}
