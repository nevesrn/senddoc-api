using System.Globalization;
using System.Text;
using Dapper;
using Microsoft.Data.SqlClient;

namespace SendDoc.Api.Services.Expedicao;

public sealed class ExpedicaoRetornoNotificacaoLote
{
    public int Consultados { get; init; }
    public int Gravados { get; init; }
    public int Pendentes { get; init; }
}

public static class ExpedicaoRetornoNotificacaoBaixa
{
    public const string Tabela = "dbo.ExpedicaoRetornoNotificacao";
    private const int Lote = 20;
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static int _schemaReady;

    public static async Task<ExpedicaoRetornoNotificacaoLote> ExecutarAsync(IConfiguration cfg, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            return await ExecutarDentroAsync(cfg, ct);
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task EnsureAsync(SqlConnection conn, CancellationToken ct)
    {
        if (Volatile.Read(ref _schemaReady) == 1)
            return;

        await conn.ExecuteAsync(new CommandDefinition("""
            IF OBJECT_ID(N'dbo.ExpedicaoRetornoNotificacao', N'U') IS NULL
            CREATE TABLE dbo.ExpedicaoRetornoNotificacao (
                Id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_ExpedicaoRetornoNotificacao PRIMARY KEY,
                ImportId UNIQUEIDENTIFIER NOT NULL,
                FileName NVARCHAR(260) NOT NULL,
                ImportedBy NVARCHAR(200) NOT NULL,
                ImportedAt DATETIME2(0) NOT NULL,
                SituacaoPlanilha NVARCHAR(40) NULL,
                DataSituacao NVARCHAR(20) NULL,
                ArquivoOrigem NVARCHAR(80) NULL,
                DataArquivo DATE NULL,
                Notificacao NVARCHAR(20) NOT NULL,
                NumeroCarteira NVARCHAR(40) NULL,
                Nome NVARCHAR(200) NULL,
                Endereco NVARCHAR(300) NULL,
                Bairro NVARCHAR(160) NULL,
                Cidade NVARCHAR(120) NULL,
                Uf NVARCHAR(8) NULL,
                Cep NVARCHAR(20) NULL,
                Ar NVARCHAR(20) NULL,
                Filial NVARCHAR(20) NULL,
                StatusAr NVARCHAR(80) NULL,
                MotivoDevolucao NVARCHAR(160) NULL,
                DataEvento DATE NULL,
                ConsultadoEm DATETIME2(0) NULL,
                ImagemBaixadaEm DATETIME2(0) NULL,
                NomeArquivo NVARCHAR(40) NULL,
                CaminhoArquivo NVARCHAR(400) NULL,
                SequencialSucesso INT NULL,
                Erro NVARCHAR(300) NULL
            );
            """, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition("""
            IF NOT EXISTS (
                SELECT 1 FROM sys.indexes
                WHERE name = N'IX_ExpedicaoRetornoNotificacao_ImportId'
                  AND object_id = OBJECT_ID(N'dbo.ExpedicaoRetornoNotificacao'))
            CREATE INDEX IX_ExpedicaoRetornoNotificacao_ImportId
                ON dbo.ExpedicaoRetornoNotificacao (ImportId, Id);
            """, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition("""
            IF EXISTS (
                SELECT 1 FROM sys.computed_columns
                 WHERE object_id = OBJECT_ID(N'dbo.ExpedicaoRetornoNotificacao')
                   AND name = N'ArCorreios')
                ALTER TABLE dbo.ExpedicaoRetornoNotificacao DROP COLUMN ArCorreios;
            """, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition("""
            IF COL_LENGTH(N'dbo.ExpedicaoRetornoNotificacao', N'ArCorreios') IS NULL
                ALTER TABLE dbo.ExpedicaoRetornoNotificacao ADD ArCorreios NVARCHAR(13) NULL;
            """, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.ExpedicaoRetornoNotificacao
               SET ArCorreios = LEFT(Ar, 13)
             WHERE LEN(Ar) = 13
               AND ArCorreios IS NULL;
            """, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition("""
            IF NOT EXISTS (
                SELECT 1 FROM sys.indexes
                WHERE name = N'UX_ExpedicaoRetornoNotificacao_Ar'
                  AND object_id = OBJECT_ID(N'dbo.ExpedicaoRetornoNotificacao'))
            CREATE UNIQUE INDEX UX_ExpedicaoRetornoNotificacao_Ar
                ON dbo.ExpedicaoRetornoNotificacao (ArCorreios)
                WHERE ArCorreios IS NOT NULL;
            """, cancellationToken: ct));
        Volatile.Write(ref _schemaReady, 1);
    }

    private static async Task<ExpedicaoRetornoNotificacaoLote> ExecutarDentroAsync(IConfiguration cfg, CancellationToken ct)
    {
        var cs = cfg.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(cs))
            throw new InvalidOperationException("DefaultConnection nao configurada.");

        var horas = Math.Max(1, cfg.GetValue("CorreiosSgd:IntervaloSemBaixaHoras", 6));
        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(ct);
        await EnsureAsync(conn, ct);

        var pendentes = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*)
              FROM dbo.ExpedicaoRetornoNotificacao
             WHERE Ar LIKE '[A-Z][A-Z][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][A-Z][A-Z]'
               AND ISNULL(StatusAr, N'') <> N'Objeto não pertence ao CNPJ consultado'
               AND ISNULL(Erro, N'') <> N'Arquivo já existia'
               AND (
                    StatusAr = N'Destruído'
                    OR (
                        ImagemBaixadaEm IS NULL
                        AND (ConsultadoEm IS NULL OR ConsultadoEm < DATEADD(hour, -@horas, SYSUTCDATETIME()))
                    )
               )
            """, new { horas }, cancellationToken: ct));

        var linhas = (await conn.QueryAsync<Linha>(new CommandDefinition($"""
            SELECT TOP ({Lote}) Id, Notificacao, Ar, NomeArquivo, CaminhoArquivo
              FROM dbo.ExpedicaoRetornoNotificacao
             WHERE Ar LIKE '[A-Z][A-Z][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][0-9][A-Z][A-Z]'
               AND ISNULL(StatusAr, N'') <> N'Objeto não pertence ao CNPJ consultado'
               AND ISNULL(Erro, N'') <> N'Arquivo já existia'
               AND (
                    StatusAr = N'Destruído'
                    OR (
                        ImagemBaixadaEm IS NULL
                        AND (ConsultadoEm IS NULL OR ConsultadoEm < DATEADD(hour, -@horas, SYSUTCDATETIME()))
                    )
               )
             ORDER BY Id
            """, new { horas }, cancellationToken: ct))).ToList();
        if (linhas.Count == 0)
            return new ExpedicaoRetornoNotificacaoLote { Pendentes = pendentes };

        var leituras = await CorreiosCwsConsulta.ConsultarArquivosAsync(cfg, linhas.Select(x => x.Ar).ToList(), ct);
        var porFaixa = leituras.ToDictionary(x => x.Faixa, StringComparer.OrdinalIgnoreCase);
        var gravados = 0;
        foreach (var linha in linhas)
        {
            if (!porFaixa.TryGetValue(linha.Ar, out var item))
            {
                await MarcarAsync(conn, linha.Id, "Sem baixa", null, null, null, null, null, "Consulta sem retorno", false, ct);
                continue;
            }

            var final = item.Status is "Entregue" or "Devolvido" or "Devolvido ao Remetente" or "Objeto Extraviado";
            if (!final || item.Jpeg is null)
            {
                await MarcarAsync(conn, linha.Id, item.Status, item.MotivoDevolucao, item.DataEvento, null, null, null, null, false, ct);
                continue;
            }

            var gravacao = await GravarAsync(conn, cfg, linha, item, ct);
            await MarcarAsync(
                conn,
                linha.Id,
                item.Status,
                item.MotivoDevolucao,
                item.DataEvento,
                gravacao.Nome,
                gravacao.Caminho,
                gravacao.Sequencial,
                gravacao.Erro,
                gravacao.Gravou,
                ct);
            if (gravacao.Gravou)
                gravados++;
        }

        return new ExpedicaoRetornoNotificacaoLote
        {
            Consultados = linhas.Count,
            Gravados = gravados,
            Pendentes = Math.Max(0, pendentes - gravados)
        };
    }

    private static async Task<Gravacao> GravarAsync(
        SqlConnection conn,
        IConfiguration cfg,
        Linha linha,
        CorreiosRetornoArquivo item,
        CancellationToken ct)
    {
        var raiz = cfg["CorreiosSgd:RetornoNotificacaoRaiz"];
        if (string.IsNullOrWhiteSpace(raiz))
            raiz = @"\\192.168.18.101\e\HAPVIDA\IMAGENS NOTIFICAÇÃO\BAIXADOS";

        var hoje = AgoraBrasil().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string pasta;
        string nome;
        int? sequencial = null;
        if (item.Status == "Entregue")
        {
            if (item.DataEvento is null)
                return new Gravacao(false, null, null, null, "Entrega sem data no rastreio");
            var dataNome = item.DataEvento.Value.ToString("ddMMyy", CultureInfo.InvariantCulture);
            sequencial = await ProximoSequencialAsync(conn, linha.Id, item.DataEvento.Value.Date, ct);
            nome = "NT" + dataNome + sequencial.Value.ToString("0000", CultureInfo.InvariantCulture);
            pasta = Path.Combine(raiz, "SUCESSO", hoje);
        }
        else
        {
            nome = "NT000" + linha.Notificacao.Trim();
            pasta = Path.Combine(raiz, "INSUCESSO", hoje, PastaMotivo(item.MotivoDevolucao));
        }

        var jpg = Path.Combine(pasta, nome + ".JPG");
        var txt = Path.Combine(pasta, nome + ".TXT");
        if (File.Exists(jpg) || File.Exists(txt))
            return new Gravacao(false, nome, pasta, null, "Arquivo já existia");

        try
        {
            Directory.CreateDirectory(pasta);
            await File.WriteAllTextAsync(txt, "<<" + linha.Notificacao.Trim() + ">>", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
            await File.WriteAllBytesAsync(jpg, item.Jpeg!, ct);
            ApagarAntigo(linha, pasta, nome);
            return new Gravacao(true, nome, pasta, sequencial, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Gravacao(false, nome, pasta, sequencial, Clip(ex.Message, 300));
        }
    }

    private static async Task<int> ProximoSequencialAsync(SqlConnection conn, long id, DateTime dataEvento, CancellationToken ct)
    {
        var atual = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT ISNULL(MAX(SequencialSucesso), 0)
              FROM dbo.ExpedicaoRetornoNotificacao WITH (UPDLOCK, HOLDLOCK)
             WHERE DataEvento = @data
               AND ImagemBaixadaEm IS NOT NULL
               AND Id <> @id
            """, new { data = dataEvento.Date, id }, cancellationToken: ct));
        return atual + 1;
    }

    private static async Task MarcarAsync(
        SqlConnection conn,
        long id,
        string status,
        string? motivo,
        DateTime? dataEvento,
        string? nome,
        string? caminho,
        int? sequencial,
        string? erro,
        bool gravou,
        CancellationToken ct)
    {
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.ExpedicaoRetornoNotificacao
               SET StatusAr = @status,
                   MotivoDevolucao = @motivo,
                   DataEvento = COALESCE(@data, DataEvento),
                   ConsultadoEm = SYSUTCDATETIME(),
                   ImagemBaixadaEm = CASE WHEN @gravou = 1 THEN SYSUTCDATETIME() ELSE ImagemBaixadaEm END,
                   NomeArquivo = COALESCE(@nome, NomeArquivo),
                   CaminhoArquivo = COALESCE(@caminho, CaminhoArquivo),
                   SequencialSucesso = CASE WHEN @gravou = 1 THEN COALESCE(@sequencial, SequencialSucesso) ELSE SequencialSucesso END,
                   Erro = @erro
             WHERE Id = @id
            """, new
        {
            id,
            status = Clip(status, 80),
            motivo = Clip(motivo, 160),
            data = dataEvento?.Date,
            nome = Clip(nome, 40),
            caminho = Clip(caminho, 400),
            sequencial,
            erro = Clip(erro, 300),
            gravou
        }, cancellationToken: ct));
    }

    private static DateTime AgoraBrasil()
    {
        var fuso = TimeZoneInfo.FindSystemTimeZoneById("E. South America Standard Time");
        return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, fuso);
    }

    private static string PastaMotivo(string? motivo)
    {
        var texto = string.IsNullOrWhiteSpace(motivo) ? "OUTROS" : motivo.Trim().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(texto.Length);
        foreach (var ch in texto)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;
            if (char.IsLetterOrDigit(ch))
                sb.Append(char.ToUpperInvariant(ch));
            else
                sb.Append(' ');
        }

        texto = sb.ToString();
        while (texto.Contains("  ", StringComparison.Ordinal))
            texto = texto.Replace("  ", " ", StringComparison.Ordinal);
        texto = texto.Trim();
        if (texto.Length == 0)
            texto = "OUTROS";
        return texto.Length <= 80 ? texto : texto[..80].Trim();
    }

    private static void ApagarAntigo(Linha linha, string pastaNova, string nomeNovo)
    {
        if (string.IsNullOrWhiteSpace(linha.CaminhoArquivo) || string.IsNullOrWhiteSpace(linha.NomeArquivo))
            return;
        if (string.Equals(linha.CaminhoArquivo.Trim(), pastaNova, StringComparison.OrdinalIgnoreCase)
            && string.Equals(linha.NomeArquivo.Trim(), nomeNovo, StringComparison.OrdinalIgnoreCase))
            return;

        foreach (var ext in new[] { ".JPG", ".TXT" })
        {
            var arquivo = Path.Combine(linha.CaminhoArquivo.Trim(), linha.NomeArquivo.Trim() + ext);
            try
            {
                if (File.Exists(arquivo))
                    File.Delete(arquivo);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static string? Clip(string? valor, int max)
    {
        if (string.IsNullOrWhiteSpace(valor))
            return null;
        var texto = valor.Trim();
        return texto.Length <= max ? texto : texto[..max];
    }

    private sealed class Linha
    {
        public long Id { get; set; }
        public string Notificacao { get; set; } = "";
        public string Ar { get; set; } = "";
        public string? NomeArquivo { get; set; }
        public string? CaminhoArquivo { get; set; }
    }

    private readonly record struct Gravacao(bool Gravou, string? Nome, string? Caminho, int? Sequencial, string? Erro);
}
