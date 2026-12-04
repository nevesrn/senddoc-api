using System.Diagnostics;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using SendDoc.HapvidaPortalEmailTestWorker;

var once = args.Any(a => a.Equals("--once", StringComparison.OrdinalIgnoreCase));
var dryRunArg = args.Any(a => a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
var forceMissing = args.Any(a => a.Equals("--force-missing", StringComparison.OrdinalIgnoreCase));
int? maxOverride = null;
string? nuFilter = null;
for (var i = 0; i < args.Length; i++)
{
    if (args[i].StartsWith("--max=", StringComparison.OrdinalIgnoreCase)
        && int.TryParse(args[i].Split('=')[1], out var maxEq) && maxEq > 0)
        maxOverride = maxEq;
    else if (args[i].Equals("--max", StringComparison.OrdinalIgnoreCase)
        && i + 1 < args.Length && int.TryParse(args[i + 1], out var maxSp) && maxSp > 0)
        maxOverride = maxSp;
    else if (args[i].StartsWith("--nu=", StringComparison.OrdinalIgnoreCase))
        nuFilter = args[i].Split('=')[1].Trim();
    else if (args[i].Equals("--nu", StringComparison.OrdinalIgnoreCase)
        && i + 1 < args.Length)
        nuFilter = args[i + 1].Trim();
}

var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddJsonFile("appsettings.local.json", optional: true, reloadOnChange: true);
var onSrv101 = Environment.MachineName.Contains("101", StringComparison.OrdinalIgnoreCase)
    || Directory.Exists(@"E:\ENTRADA\ENVIOS_HAPVIDA");
var onSrv115 = Environment.MachineName.Contains("115", StringComparison.OrdinalIgnoreCase)
    || Directory.Exists(@"F:\ENTRADA\ENVIOS_HAPVIDA");
if (onSrv101)
    builder.Configuration.AddJsonFile("appsettings.srv101.json", optional: true, reloadOnChange: true);
else if (onSrv115)
    builder.Configuration.AddJsonFile("appsettings.srv115.json", optional: true, reloadOnChange: true);
builder.Configuration.AddEnvironmentVariables();
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options =>
{
    options.TimestampFormat = "yyyy-MM-dd HH:mm:ss ";
    options.SingleLine = true;
});
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "SendDoc Hapvida Portal Email Test";
});
builder.Services.AddHttpClient<GraficaUploader>();
builder.Services.AddSingleton<ProcessadoPathResolver>();
builder.Services.AddHostedService<PortalEmailTestWorker>();
builder.Services.AddSingleton(new WorkerCliOptions(once, dryRunArg, forceMissing, maxOverride, nuFilter));
await builder.Build().RunAsync();

sealed record WorkerCliOptions(bool Once, bool DryRun, bool ForceMissing, int? MaxOverride, string? NuFilter);

sealed class PortalEmailTestWorker(
    IConfiguration cfg,
    ILogger<PortalEmailTestWorker> log,
    ProcessadoPathResolver paths,
    GraficaUploader grafica,
    WorkerCliOptions cli,
    IHostApplicationLifetime lifetime) : BackgroundService
{
    private static readonly HashSet<string> PermanentSkip = new(StringComparer.OrdinalIgnoreCase)
    {
        "JA_TEM_PDF", "NAO_EXIGE_E", "TIPO_BE", "TIPO_PJ", "STATUS_PORTAL"
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var poll = Math.Max(1, cfg.GetValue("PortalEmailTest:PollMinutes", 5));
        log.LogInformation(
            "[OK] Worker iniciado. PollMinutes={Poll} LookbackDays={Days} DryRun={Dry} Once={Once} Force={Force} Max={Max} Nu={Nu}",
            poll,
            cfg.GetValue("PortalEmailTest:LookbackDays", 14),
            cli.DryRun || cfg.GetValue("PortalEmailTest:DryRun", false),
            cli.Once,
            cli.ForceMissing || cfg.GetValue("PortalEmailTest:ForceMissing", false),
            cli.MaxOverride ?? cfg.GetValue("PortalEmailTest:MaxPerRound", 2),
            cli.NuFilter ?? "-");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "[ERRO] Falha no ciclo do portal email test.");
                WriteHeartbeat(ok: false, enviados: 0, pulados: 0, erros: 1, erro: ex.GetType().Name);
            }

            if (cli.Once)
            {
                log.LogInformation("[OK] --once concluido.");
                break;
            }

            log.LogInformation("[OK] Ciclo concluido. Aguardando {Poll} min.", poll);
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(poll), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        log.LogInformation("[OK] Worker encerrado.");
        if (cli.Once)
            lifetime.StopApplication();
    }

    async Task RunOnceAsync(CancellationToken ct)
    {
        if (!cfg.GetValue("PortalEmailTest:Enabled", true))
        {
            log.LogInformation("[OK] PortalEmailTest:Enabled=false. Ciclo ignorado.");
            return;
        }

        var dry = cli.DryRun || cfg.GetValue("PortalEmailTest:DryRun", false);
        var cs = cfg.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(cs))
            throw new InvalidOperationException("DefaultConnection ausente. Use appsettings.local.json.");

        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);

        var lookback = Math.Max(1, cfg.GetValue("PortalEmailTest:LookbackDays", 14));
        var maxPerRound = Math.Max(1, cli.MaxOverride ?? cfg.GetValue("PortalEmailTest:MaxPerRound", 2));
        var forceMissing = cli.ForceMissing || cfg.GetValue("PortalEmailTest:ForceMissing", false);
        var retryHours = Math.Max(1, cfg.GetValue("PortalEmailTest:RetryHours", 6));
        var operador = cfg["PortalEmailTest:Operador"] ?? "portal-teste-auto";

        if (forceMissing)
        {
            await RunForceMissingAsync(cn, dry, maxPerRound, retryHours, operador, ct);
            return;
        }

        var preprocessos = (await cn.QueryAsync<PreprocessoRow>(new CommandDefinition("""
            SELECT Id, ArquivoSaida, CaminhoSaida, Vencimento, QtdEmailS, StatusEntrada, DtPreprocesso
              FROM dbo.Hapvida_Preprocesso_Entrada_PF WITH (NOLOCK)
             WHERE DtPreprocesso >= DATEADD(day, -@days, SYSUTCDATETIME())
               AND StatusEntrada NOT IN ('CANCELADO', 'SUBSTITUIDO', 'ERRO')
               AND CaminhoSaida LIKE N'%PROCESSADO%'
             ORDER BY DtPreprocesso DESC
            """, new { days = lookback }, commandTimeout: 60, cancellationToken: ct))).ToList();

        log.LogInformation("[OK] Preprocesso PROCESSADO no recorte: {Qtd}", preprocessos.Count);

        var enviados = 0;
        var pulados = 0;
        var erros = 0;
        var vistos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pre in preprocessos)
        {
            if (enviados >= maxPerRound || erros >= maxPerRound)
                break;
            if (ct.IsCancellationRequested)
                break;
            if (EmailTestNameParser.TryParse(pre.ArquivoSaida, out var preParsed) && preParsed is not null
                && !vistos.Add(preParsed.NuRemessa))
                continue;
            if (!string.IsNullOrWhiteSpace(cli.NuFilter)
                && (preParsed is null
                    || !string.Equals(preParsed.NuRemessa, cli.NuFilter, StringComparison.OrdinalIgnoreCase)))
                continue;

            var result = await ProcessPreprocessoAsync(cn, pre, dry, retryHours, operador, ct);
            switch (result)
            {
                case "OK": enviados++; break;
                case "ERRO": erros++; break;
                default: pulados++; break;
            }
        }

        WriteHeartbeat(ok: erros == 0, enviados, pulados, erros, erro: null);
        log.LogInformation("[OK] Ciclo enviados={Ok} pulados={Skip} erros={Err} dry={Dry}", enviados, pulados, erros, dry);
    }

    async Task RunForceMissingAsync(
        SqlConnection cn,
        bool dry,
        int maxPerRound,
        int retryHours,
        string operador,
        CancellationToken ct)
    {
        var missing = (await cn.QueryAsync<MissingRow>(new CommandDefinition("""
            ;WITH arq AS (
              SELECT RemessaId,
                     MAX(CASE WHEN EhCop = 0 AND ISNULL(QtdEnvioS,0) > 0 THEN 1 ELSE 0 END) AS PrecisaE53,
                     MAX(CASE WHEN EhCop = 1 AND ISNULL(QtdEnvioS,0) > 0 THEN 1 ELSE 0 END) AS PrecisaE54
                FROM dbo.Hapvida_Remessa_Arquivo
               GROUP BY RemessaId
            ),
            pdf AS (
              SELECT RemessaId,
                     MAX(CASE WHEN TpEnvio='E' AND TpEspecie=53 THEN FlStatus END) AS FlE53,
                     MAX(CASE WHEN TpEnvio='E' AND TpEspecie=54 THEN FlStatus END) AS FlE54
                FROM dbo.Hapvida_Remessa_Pdf
               GROUP BY RemessaId
            )
            SELECT r.NuRemessa, 53 AS TpEspecie, r.StatusPortal, r.DtVencimento
              FROM dbo.Hapvida_Remessa_Aprovacao r
              JOIN arq a ON a.RemessaId = r.Id
              LEFT JOIN pdf p ON p.RemessaId = r.Id
             WHERE r.TipoLote = 'PF'
               AND r.StatusPortal = 'AguardandoTeste'
               AND a.PrecisaE53 = 1 AND ISNULL(p.FlE53,'') NOT IN ('P','V','F')
            UNION ALL
            SELECT r.NuRemessa, 54, r.StatusPortal, r.DtVencimento
              FROM dbo.Hapvida_Remessa_Aprovacao r
              JOIN arq a ON a.RemessaId = r.Id
              LEFT JOIN pdf p ON p.RemessaId = r.Id
             WHERE r.TipoLote = 'PF'
               AND r.StatusPortal = 'AguardandoTeste'
               AND a.PrecisaE54 = 1 AND ISNULL(p.FlE54,'') NOT IN ('P','V','F')
             ORDER BY DtVencimento, NuRemessa, TpEspecie
            """, commandTimeout: 90, cancellationToken: ct))).ToList();

        log.LogInformation("[OK] Portal sem teste EMAIL: {Qtd}", missing.Count);
        var disk = paths.IndexEmailFiles();
        log.LogInformation("[OK] *_EMAIL em PROCESSADO indexados: {Qtd}", disk.Count);

        var enviados = 0;
        var pulados = 0;
        var erros = 0;
        var semArquivo = 0;

        foreach (var item in missing)
        {
            if (enviados >= maxPerRound || erros >= maxPerRound)
                break;
            if (ct.IsCancellationRequested)
                break;
            if (!string.IsNullOrWhiteSpace(cli.NuFilter)
                && !string.Equals(item.NuRemessa, cli.NuFilter, StringComparison.OrdinalIgnoreCase))
                continue;

            string? emailPath = null;
            if (disk.TryGetValue((item.NuRemessa, item.TpEspecie), out var indexed))
                emailPath = indexed;

            PreprocessoRow? pre = await cn.QueryFirstOrDefaultAsync<PreprocessoRow>(new CommandDefinition("""
                SELECT TOP 1 Id, ArquivoSaida, CaminhoSaida, Vencimento, QtdEmailS, StatusEntrada, DtPreprocesso
                  FROM dbo.Hapvida_Preprocesso_Entrada_PF WITH (NOLOCK)
                 WHERE ArquivoSaida LIKE '%' + @nu + '%'
                   AND StatusEntrada NOT IN ('CANCELADO', 'ERRO')
                 ORDER BY DtPreprocesso DESC
                """, new { nu = item.NuRemessa }, commandTimeout: 30, cancellationToken: ct));

            if (emailPath is null && pre is not null)
            {
                var dir = paths.ResolveProcessadoDir(pre.CaminhoSaida);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                {
                    emailPath = Directory.EnumerateFiles(dir, "*.TXT", SearchOption.TopDirectoryOnly)
                        .Concat(Directory.EnumerateFiles(dir, "*.txt", SearchOption.TopDirectoryOnly))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .FirstOrDefault(f =>
                            EmailTestNameParser.TryParse(f, out var p)
                            && p is not null
                            && p.NuRemessa == item.NuRemessa
                            && p.TpEnvio == "E"
                            && p.TpEspecie == item.TpEspecie);
                }
            }

            if (emailPath is null || !File.Exists(emailPath))
            {
                semArquivo++;
                await UpsertAutoAsync(cn, pre?.Id ?? 0, item.NuRemessa, item.TpEspecie, item.NuRemessa + "_EMAIL", null, null,
                    "PULADO", "EMAIL_AUSENTE", "Sem *_EMAIL processado visivel para forcar o teste.", ct);
                pulados++;
                continue;
            }

            if (!EmailTestNameParser.TryParse(emailPath, out var parsed) || parsed is null)
            {
                pulados++;
                continue;
            }

            pre ??= new PreprocessoRow
            {
                Id = 0,
                ArquivoSaida = Path.GetFileName(emailPath),
                CaminhoSaida = emailPath,
                StatusEntrada = "FORCADO"
            };

            var result = await ProcessEmailAsync(cn, pre, emailPath, parsed, dry, retryHours, operador, ct);
            switch (result)
            {
                case "OK": enviados++; break;
                case "ERRO": erros++; break;
                default: pulados++; break;
            }
        }

        WriteHeartbeat(ok: erros == 0, enviados, pulados, erros, erro: null);
        log.LogInformation(
            "[OK] Force enviados={Ok} pulados={Skip} semArquivo={NoFile} erros={Err} dry={Dry}",
            enviados, pulados, semArquivo, erros, dry);
    }

    async Task<string> ProcessPreprocessoAsync(
        SqlConnection cn,
        PreprocessoRow pre,
        bool dry,
        int retryHours,
        string operador,
        CancellationToken ct)
    {
        if (!EmailTestNameParser.TryParse(pre.ArquivoSaida, out var saidaParsed) || saidaParsed is null)
            return "PULADO";

        var nu = saidaParsed.NuRemessa;
        var dir = paths.ResolveProcessadoDir(pre.CaminhoSaida);
        if (string.IsNullOrWhiteSpace(dir))
        {
            await UpsertAutoAsync(cn, pre.Id, nu, saidaParsed.TpEspecie, pre.ArquivoSaida, pre.CaminhoSaida, null,
                "PULADO", "PASTA_AUSENTE", "PROCESSADO nao visivel nesta maquina.", ct);
            return "PULADO";
        }

        var emails = Directory.EnumerateFiles(dir, "*.TXT", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(dir, "*.txt", SearchOption.TopDirectoryOnly))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(EmailTestNameParser.IsEmailTestName)
            .Select(f => new { Path = f, Ok = EmailTestNameParser.TryParse(f, out var p), Parsed = p })
            .Where(x => x.Ok && x.Parsed is not null && x.Parsed.NuRemessa == nu && x.Parsed.TpEnvio == "E")
            .GroupBy(x => x.Parsed!.TpEspecie)
            .Select(g => g.First())
            .ToList();

        if (emails.Count == 0)
        {
            await UpsertAutoAsync(cn, pre.Id, nu, saidaParsed.TpEspecie, pre.ArquivoSaida, dir, null,
                "PULADO", "EMAIL_AUSENTE", "Lote processado sem irmao *_EMAIL no PROCESSADO.", ct);
            return "PULADO";
        }

        var last = "PULADO";
        foreach (var email in emails)
        {
            last = await ProcessEmailAsync(cn, pre, email.Path, email.Parsed!, dry, retryHours, operador, ct);
            if (last == "OK")
                return last;
        }
        return last;
    }

    async Task<string> ProcessEmailAsync(
        SqlConnection cn,
        PreprocessoRow pre,
        string emailPath,
        EmailTestNameParser.Parsed parsed,
        bool dry,
        int retryHours,
        string operador,
        CancellationToken ct)
    {
        var auto = await cn.QueryFirstOrDefaultAsync<AutoRow>(new CommandDefinition("""
            SELECT Id, Status, MotivoCodigo, DtAtualizacao
              FROM dbo.Hapvida_Remessa_TesteEmailAuto
             WHERE NuRemessa = @nu AND TpEspecie = @esp
            """, new { nu = parsed.NuRemessa, esp = parsed.TpEspecie }, cancellationToken: ct));

        if (auto is not null)
        {
            if (string.Equals(auto.Status, "OK", StringComparison.OrdinalIgnoreCase))
                return "PULADO";
            if (string.Equals(auto.Status, "PULADO", StringComparison.OrdinalIgnoreCase)
                && PermanentSkip.Contains(auto.MotivoCodigo ?? ""))
                return "PULADO";
            if (string.Equals(auto.Status, "ERRO", StringComparison.OrdinalIgnoreCase)
                && retryHours > 0
                && auto.DtAtualizacao > DateTime.UtcNow.AddHours(-retryHours))
                return "PULADO";
        }

        var remessa = await cn.QueryFirstOrDefaultAsync<RemessaRow>(new CommandDefinition("""
            SELECT Id, NuRemessa, TipoLote, StatusPortal
              FROM dbo.Hapvida_Remessa_Aprovacao
             WHERE NuRemessa = @nu
            """, new { nu = parsed.NuRemessa }, cancellationToken: ct));

        if (remessa is null)
        {
            await UpsertAutoAsync(cn, pre.Id, parsed.NuRemessa, parsed.TpEspecie, Path.GetFileName(emailPath), emailPath, null,
                "PULADO", "REMESSA_AUSENTE", "Remessa ainda nao esta no portal.", ct);
            return "PULADO";
        }

        var tipo = (remessa.TipoLote ?? "").Trim().ToUpperInvariant();
        if (tipo == "BE")
        {
            await UpsertAutoAsync(cn, pre.Id, parsed.NuRemessa, parsed.TpEspecie, Path.GetFileName(emailPath), emailPath, null,
                "PULADO", "TIPO_BE", "BE nao recebe teste de e-mail.", ct);
            return "PULADO";
        }
        if (tipo is "PJ" or "MISTO")
        {
            await UpsertAutoAsync(cn, pre.Id, parsed.NuRemessa, parsed.TpEspecie, Path.GetFileName(emailPath), emailPath, null,
                "PULADO", "TIPO_PJ", "Somente remessa PF envia teste EMAIL automaticamente.", ct);
            return "PULADO";
        }
        if (tipo != "PF")
        {
            await UpsertAutoAsync(cn, pre.Id, parsed.NuRemessa, parsed.TpEspecie, Path.GetFileName(emailPath), emailPath, null,
                "PULADO", "TIPO_PJ", "TipoLote nao PF.", ct);
            return "PULADO";
        }

        var stPortal = (remessa.StatusPortal ?? "").Trim();
        if (stPortal is "Aprovado" or "Finalizado" or "Automatico")
        {
            await UpsertAutoAsync(cn, pre.Id, parsed.NuRemessa, parsed.TpEspecie, Path.GetFileName(emailPath), emailPath, null,
                "PULADO", "STATUS_PORTAL", "StatusPortal=" + stPortal, ct);
            return "PULADO";
        }

        if (!await ExigeEmailAsync(cn, remessa.Id, parsed.TpEspecie, ct))
        {
            await UpsertAutoAsync(cn, pre.Id, parsed.NuRemessa, parsed.TpEspecie, Path.GetFileName(emailPath), emailPath, null,
                "PULADO", "NAO_EXIGE_E", "Remessa PF sem canal S para esta especie.", ct);
            return "PULADO";
        }

        var flAtual = await cn.QueryFirstOrDefaultAsync<string>(new CommandDefinition("""
            SELECT FlStatus FROM dbo.Hapvida_Remessa_Pdf
             WHERE RemessaId = @id AND TpEnvio = 'E' AND TpEspecie = @esp
            """, new { id = remessa.Id, esp = parsed.TpEspecie }, cancellationToken: ct));
        if (!string.IsNullOrEmpty(flAtual) && flAtual is "P" or "V" or "F")
        {
            await UpsertAutoAsync(cn, pre.Id, parsed.NuRemessa, parsed.TpEspecie, Path.GetFileName(emailPath), emailPath, null,
                "PULADO", "JA_TEM_PDF", "Ja existe PDF E-" + parsed.TpEspecie + " com status " + flAtual + ".", ct);
            return "PULADO";
        }

        if (dry)
        {
            log.LogInformation("[DRY] {Nu} E-{Esp} {File}", parsed.NuRemessa, parsed.TpEspecie, Path.GetFileName(emailPath));
            return "PULADO";
        }

        if (!grafica.IsConfigured)
            throw new InvalidOperationException("HapvidaGrafica nao configurada.");

        try
        {
            var pdfPath = await GerarPdfIsoladoAsync(emailPath, ct);
            var pdfName = Path.GetFileName(pdfPath);
            await using var fs = File.OpenRead(pdfPath);
            var upload = await grafica.UploadAsync(parsed.NuRemessa, "E", parsed.TpEspecie, operador, fs, pdfName, ct);
            if (!upload.Sucesso)
                throw new InvalidOperationException(upload.Mensagem ?? "Upload rejeitado.");

            await cn.ExecuteAsync(new CommandDefinition("""
                MERGE dbo.Hapvida_Remessa_Pdf AS tgt
                USING (SELECT @RemessaId AS RemessaId, 'E' AS TpEnvio, @TpEspecie AS TpEspecie) AS src
                   ON tgt.RemessaId = src.RemessaId AND tgt.TpEnvio = src.TpEnvio AND tgt.TpEspecie = src.TpEspecie
                WHEN MATCHED THEN
                    UPDATE SET NomeArquivoPdf = @Nome, FlStatus = 'P', DsMotivoRejeicao = NULL,
                               CdRetornoPdf = @Cd, NmOperador = @Op, DtUpload = SYSUTCDATETIME(), DtValidacao = NULL
                WHEN NOT MATCHED THEN
                    INSERT (RemessaId, TpEnvio, TpEspecie, NomeArquivoPdf, FlStatus, CdRetornoPdf, NmOperador, DtUpload)
                    VALUES (@RemessaId, 'E', @TpEspecie, @Nome, 'P', @Cd, @Op, SYSUTCDATETIME());
                """,
                new
                {
                    RemessaId = remessa.Id,
                    TpEspecie = parsed.TpEspecie,
                    Nome = pdfName,
                    Cd = (object?)upload.CdRetornoPdf ?? DBNull.Value,
                    Op = operador
                },
                cancellationToken: ct));

            await RecalcularStatusPortalAsync(cn, remessa.Id, ct);
            await UpsertAutoAsync(cn, pre.Id, parsed.NuRemessa, parsed.TpEspecie, Path.GetFileName(emailPath), emailPath, pdfName,
                "OK", "ENVIADO", upload.Mensagem ?? "PDF de teste EMAIL enviado.", ct);
            log.LogInformation("[OK] Enviado {Nu} E-{Esp} {Pdf}", parsed.NuRemessa, parsed.TpEspecie, pdfName);
            return "OK";
        }
        catch (Exception ex)
        {
            log.LogError(ex, "[ERRO] {Nu} E-{Esp}", parsed.NuRemessa, parsed.TpEspecie);
            await UpsertAutoAsync(cn, pre.Id, parsed.NuRemessa, parsed.TpEspecie, Path.GetFileName(emailPath), emailPath, null,
                "ERRO", "FALHA", Truncate(ex.Message), ct);
            return "ERRO";
        }
    }

    async Task<bool> ExigeEmailAsync(SqlConnection cn, long remessaId, int tpEspecie, CancellationToken ct)
    {
        var arquivos = (await cn.QueryAsync<(bool EhCop, int? QtdEnvioS, int? QtdEnvioN)>(new CommandDefinition("""
            SELECT EhCop, QtdEnvioS, QtdEnvioN
              FROM dbo.Hapvida_Remessa_Arquivo
             WHERE RemessaId = @id
            """, new { id = remessaId }, cancellationToken: ct))).ToList();

        var cop = tpEspecie == 54;
        var grupo = arquivos.Where(a => a.EhCop == cop).ToList();
        if (grupo.Count == 0)
            return false;

        var hasS = grupo.Any(a => (a.QtdEnvioS ?? 0) > 0);
        var hasN = grupo.Any(a => (a.QtdEnvioN ?? 0) > 0);
        var knowsSn = grupo.Any(a => a.QtdEnvioS.HasValue || a.QtdEnvioN.HasValue);
        if (knowsSn && (hasS || hasN))
            return hasS;
        return true;
    }

    async Task RecalcularStatusPortalAsync(SqlConnection cn, long remessaId, CancellationToken ct)
    {
        var pdfs = (await cn.QueryAsync<(string TpEnvio, int TpEspecie, string FlStatus)>(new CommandDefinition("""
            SELECT TpEnvio, TpEspecie, FlStatus
              FROM dbo.Hapvida_Remessa_Pdf
             WHERE RemessaId = @id
            """, new { id = remessaId }, cancellationToken: ct))).ToList();

        string portal;
        if (pdfs.Count == 0) portal = "EmConferencia";
        else if (pdfs.Any(p => p.FlStatus == "R")) portal = "Rejeitado";
        else if (pdfs.All(p => p.FlStatus == "F")) portal = "Finalizado";
        else if (pdfs.All(p => p.FlStatus is "V" or "F") && pdfs.Any(p => p.FlStatus == "V")) portal = "Aprovado";
        else portal = "EmConferencia";

        await cn.ExecuteAsync(new CommandDefinition("""
            UPDATE dbo.Hapvida_Remessa_Aprovacao
               SET StatusPortal = @st, DtStatusHapvida = SYSUTCDATETIME()
             WHERE Id = @id AND TipoLote = 'PF'
            """, new { id = remessaId, st = portal }, cancellationToken: ct));
    }

    async Task<string> GerarPdfIsoladoAsync(string emailSource, CancellationToken ct)
    {
        var exe = cfg["PortalEmailTest:BoletosGerarPdfExe"]
            ?? @"C:\ENTRADA\LOG\BoletosGerarPdf\bin\Release\net472\BoletosGerarPdf.exe";
        if (!File.Exists(exe))
            throw new FileNotFoundException("BoletosGerarPdf.exe nao encontrado.", exe);

        var workRoot = cfg["PortalEmailTest:WorkRoot"]
            ?? @"C:\ENTRADA\LOG\HapvidaPortalEmailTestWorker";
        var job = Path.Combine(workRoot, "jobs", DateTime.Now.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
        var home = Path.Combine(job, "home");
        var entrada = Path.Combine(job, "entrada");
        var saida = Path.Combine(job, "saida");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(entrada);
        Directory.CreateDirectory(saida);

        var destTxt = Path.Combine(entrada, Path.GetFileName(emailSource));
        File.Copy(emailSource, destTxt, overwrite: false);

        EncerrarGeradorOrfao(exe);
        using var mutex = new Mutex(false, @"Global\BoletosGerarPdf-portal-email-test");
        var got = false;
        try
        {
            log.LogInformation("[...] gerando PDF {File}", Path.GetFileName(emailSource));
            try
            {
                got = mutex.WaitOne(TimeSpan.FromSeconds(20));
            }
            catch (AbandonedMutexException)
            {
                got = true;
            }
            if (!got)
            {
                EncerrarGeradorOrfao(exe);
                throw new TimeoutException("BoletosGerarPdf ocupado (mutex 20s). Feche BoletosGerarPdf.exe no 115 e rode de novo.");
            }

            var timeoutMin = Math.Max(1, cfg.GetValue("PortalEmailTest:BoletosGerarPdfTimeoutMinutes", 3));
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"\"{entrada}\" \"{saida}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.Environment["BOLETOS_GERARPDF_HOME"] = home;
            var resource = cfg["PortalEmailTest:ResourcePath"];
            if (!string.IsNullOrWhiteSpace(resource))
                psi.Environment["BOLETOS_GERARPDF_RESOURCE"] = resource;

            using var p = Process.Start(psi)
                ?? throw new InvalidOperationException("Falha ao iniciar BoletosGerarPdf.");
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMinutes(timeoutMin));
            string stdout;
            string stderr;
            try
            {
                var readOut = p.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                var readErr = p.StandardError.ReadToEndAsync(timeoutCts.Token);
                await p.WaitForExitAsync(timeoutCts.Token);
                stdout = await readOut;
                stderr = await readErr;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { p.Kill(entireProcessTree: true); } catch { /* ignore */ }
                throw new TimeoutException("BoletosGerarPdf excedeu " + timeoutMin + " min.");
            }

            if (p.ExitCode != 0)
                throw new InvalidOperationException("BoletosGerarPdf codigo " + p.ExitCode + ". " + Truncate(stderr + " " + stdout));
        }
        finally
        {
            if (got)
            {
                try { mutex.ReleaseMutex(); }
                catch (ApplicationException) { /* lock ja liberado */ }
            }
        }

        var pdfs = Directory.GetFiles(saida, "*.pdf", SearchOption.TopDirectoryOnly);
        if (pdfs.Length == 0)
            throw new InvalidOperationException("BoletosGerarPdf nao gerou PDF.");
        return pdfs[0];
    }

    static async Task UpsertAutoAsync(
        SqlConnection cn,
        long preprocessoId,
        string nuRemessa,
        int tpEspecie,
        string emailName,
        string? emailPath,
        string? pdfName,
        string status,
        string motivo,
        string mensagem,
        CancellationToken ct)
    {
        await cn.ExecuteAsync(new CommandDefinition("""
            MERGE dbo.Hapvida_Remessa_TesteEmailAuto AS tgt
            USING (SELECT @Nu AS NuRemessa, @Esp AS TpEspecie) AS src
               ON tgt.NuRemessa = src.NuRemessa AND tgt.TpEspecie = src.TpEspecie
            WHEN MATCHED THEN
                UPDATE SET PreprocessoId = @PreId, EmailFileName = @Nome, EmailFullPath = @Path,
                           PdfFileName = COALESCE(@Pdf, tgt.PdfFileName), Status = @St,
                           MotivoCodigo = @Motivo, Mensagem = @Msg, DtAtualizacao = SYSUTCDATETIME()
            WHEN NOT MATCHED THEN
                INSERT (PreprocessoId, NuRemessa, TpEspecie, EmailFileName, EmailFullPath, PdfFileName, Status, MotivoCodigo, Mensagem)
                VALUES (@PreId, @Nu, @Esp, @Nome, @Path, @Pdf, @St, @Motivo, @Msg);
            """,
            new
            {
                PreId = preprocessoId,
                Nu = nuRemessa,
                Esp = tpEspecie,
                Nome = emailName,
                Path = (object?)emailPath ?? DBNull.Value,
                Pdf = (object?)pdfName ?? DBNull.Value,
                St = status,
                Motivo = motivo,
                Msg = Truncate(mensagem)
            },
            cancellationToken: ct));
    }

    void WriteHeartbeat(bool ok, int enviados, int pulados, int erros, string? erro)
    {
        var path = cfg["PortalEmailTest:HeartbeatPath"]
                   ?? Path.Combine(AppContext.BaseDirectory, "heartbeat.json");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                utc = DateTimeOffset.UtcNow.ToString("o"),
                service = "HapvidaPortalEmailTestWorker",
                ok,
                enviados,
                pulados,
                erros,
                erro
            }));
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Nao gravou heartbeat em {Path}", path);
        }
    }

    static void EncerrarGeradorOrfao(string exe)
    {
        try
        {
            var full = Path.GetFullPath(exe);
            foreach (var p in Process.GetProcessesByName("BoletosGerarPdf"))
            {
                try
                {
                    var path = p.MainModule?.FileName ?? "";
                    if (path.Equals(full, StringComparison.OrdinalIgnoreCase)
                        || path.Contains("HapvidaPortalEmailTestWorker", StringComparison.OrdinalIgnoreCase))
                    {
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(3000);
                    }
                }
                catch
                {
                    /* ignore */
                }
            }
        }
        catch
        {
            /* ignore */
        }
    }

    static string Truncate(string? s) =>
        string.IsNullOrEmpty(s) || s.Length <= 900 ? (s ?? "") : s[..900];

    sealed class PreprocessoRow
    {
        public long Id { get; set; }
        public string ArquivoSaida { get; set; } = "";
        public string CaminhoSaida { get; set; } = "";
        public string? Vencimento { get; set; }
        public int QtdEmailS { get; set; }
        public string StatusEntrada { get; set; } = "";
        public DateTime DtPreprocesso { get; set; }
    }

    sealed class RemessaRow
    {
        public long Id { get; set; }
        public string NuRemessa { get; set; } = "";
        public string? TipoLote { get; set; }
        public string? StatusPortal { get; set; }
    }

    sealed class MissingRow
    {
        public string NuRemessa { get; set; } = "";
        public int TpEspecie { get; set; }
        public string? StatusPortal { get; set; }
        public DateTime? DtVencimento { get; set; }
    }

    sealed class AutoRow
    {
        public long Id { get; set; }
        public string Status { get; set; } = "";
        public string? MotivoCodigo { get; set; }
        public DateTime DtAtualizacao { get; set; }
    }
}
