using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using NotificacaoRemessaBackfill;
using SendDoc.Api.Services.HapvidaNotificacao;

var argsMap = ParseArgs(args);
var dryRun = argsMap.ContainsKey("dry-run");

var apiRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
var config = new ConfigurationBuilder()
    .SetBasePath(apiRoot)
    .AddJsonFile("appsettings.json", optional: true)
    .AddJsonFile("appsettings.local.json", optional: true)
    .Build();

var cs = Environment.GetEnvironmentVariable("SENDDOC_CONNECTION_STRING")
    ?? config.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(cs))
{
    Console.Error.WriteLine("DefaultConnection ausente (appsettings.local.json ou SENDDOC_CONNECTION_STRING).");
    return 1;
}

if (argsMap.ContainsKey("migrate-paths"))
{
    await using var cnMig = new SqlConnection(cs);
    await cnMig.OpenAsync();
    return await MigratePathsCommand.RunAsync(cnMig, dryRun);
}

var dia = argsMap.GetValueOrDefault("dia") ?? argsMap.GetValueOrDefault("d");
if (string.IsNullOrWhiteSpace(dia) || dia.Length != 8 || !dia.All(char.IsDigit))
{
    PrintUsage();
    return 1;
}

var raiz = argsMap.GetValueOrDefault("raiz")
    ?? @"E:\ENTRADA\ENVIOS_HAPVIDA";
var purge = argsMap.ContainsKey("purge");

if (purge)
{
    await using var cnPurge = new SqlConnection(cs);
    await cnPurge.OpenAsync();
    Console.WriteLine($"Purge portal | dia={dia} | dryRun={dryRun}");
    var purged = await PurgePortalDiaAsync(cnPurge, dia, dryRun);
    Console.WriteLine(dryRun
        ? $"Purge dry-run: {purged} remessa(s) (nao apaga arquivos no 115)."
        : $"Purge OK: {purged} remessa(s) removidas do portal.");
    return 0;
}

var pastaDia = Path.Combine(raiz, "Downloads", "Notificacao", dia);
if (!Directory.Exists(pastaDia))
{
    pastaDia = Path.Combine(raiz, "DOWNLOADS", "Notificacao", dia);
}
if (!Directory.Exists(pastaDia))
{
    Console.Error.WriteLine("Pasta do dia nao encontrada: " + pastaDia);
    return 1;
}

var txts = Directory.GetFiles(pastaDia, "NT_*.TXT", SearchOption.TopDirectoryOnly)
    .Concat(Directory.GetFiles(pastaDia, "NT_*.txt", SearchOption.TopDirectoryOnly))
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
    .ToList();

Console.WriteLine($"Backfill notificacao | dia={dia} | raiz={raiz}");
Console.WriteLine($"Pasta: {pastaDia} | arquivos NT: {txts.Count} | dryRun={dryRun}");

if (txts.Count == 0)
    return 0;

var dtDownload = NotificacaoRemessaPipelineWriter.DtDownloadFromDiaPasta(dia);
var ok = 0;
var fail = 0;

await using var cn = new SqlConnection(cs);
await cn.OpenAsync();

foreach (var txt in txts)
{
    var nome = Path.GetFileName(txt);
    if (!NotificacaoRemessaPipelineWriter.TryParseNt(nome, out _, out _, out _, out _))
    {
        Console.WriteLine($"SKIP {nome} (padrao invalido)");
        continue;
    }

    var zip = Path.ChangeExtension(txt, ".zip");
    if (!File.Exists(zip))
        zip = Directory.GetFiles(pastaDia, Path.GetFileNameWithoutExtension(txt) + ".zip", SearchOption.TopDirectoryOnly)
            .FirstOrDefault();

    if (dryRun)
    {
        Console.WriteLine($"DRY {nome} zip={(zip != null && File.Exists(zip) ? Path.GetFileName(zip) : "—")}");
        ok++;
        continue;
    }

    try
    {
        var r = await NotificacaoRemessaPipelineWriter.ProcessarArquivoAsync(
            cn, txt, raiz, dia, zip, dtDownload);
        Console.WriteLine(
            $"OK {nome} remessa={r.NuRemessa} total={r.QtdTotal} email={r.QtdEmail} impresso={r.QtdImpresso} erro={r.QtdErro}");
        ok++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"ERR {nome}: {ex.Message}");
        fail++;
    }
}

Console.WriteLine($"Concluido: ok={ok} fail={fail}");
return fail > 0 ? 2 : 0;

static Dictionary<string, string> ParseArgs(string[] argv)
{
    var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (var i = 0; i < argv.Length; i++)
    {
        var a = argv[i];
        if (!a.StartsWith('-')) continue;
        var key = a.TrimStart('-').Replace("--", "");
        if (i + 1 < argv.Length && !argv[i + 1].StartsWith('-'))
        {
            map[key] = argv[i + 1];
            i++;
        }
        else
            map[key] = "true";
    }
    return map;
}

static async Task<int> PurgePortalDiaAsync(SqlConnection cn, string dia, bool dryRun)
{
    const string listSql = """
SELECT Id, NuRemessa, NuArquivo, NomeOriginal, DtDownload, CaminhoPipelineBase
  FROM dbo.Notificacao_Remessa_Aprovacao
 WHERE CaminhoPipelineBase LIKE @like OR CaminhoRecebido LIKE @like
    OR (CaminhoPipelineBase IS NULL AND CaminhoRecebido IS NULL
        AND CAST(DtDownload AS DATE) = @dtDate)
 ORDER BY NuRemessa, NuArquivo
""";
    var like = "%" + dia + "%";
    var dtDate = NotificacaoRemessaPipelineWriter.DtDownloadFromDiaPasta(dia).Date;
    var rows = (await Dapper.SqlMapper.QueryAsync<(long Id, string NuRemessa, string NuArquivo, string NomeOriginal, DateTime DtDownload, string? CaminhoPipelineBase)>(
        cn, listSql, new { like, dtDate })).ToList();

    foreach (var r in rows)
        Console.WriteLine($"  {r.NuRemessa}/{r.NuArquivo} {r.NomeOriginal} pipeline={r.CaminhoPipelineBase ?? "—"}");

    if (dryRun || rows.Count == 0)
        return rows.Count;

    await using var tx = await cn.BeginTransactionAsync();
    var ids = rows.Select(r => r.Id).ToList();
    await Dapper.SqlMapper.ExecuteAsync(cn, """
DELETE FROM dbo.Notificacao_Remessa_Arquivo WHERE RemessaId IN @ids
""", new { ids }, tx);
    await Dapper.SqlMapper.ExecuteAsync(cn, """
DELETE FROM dbo.Notificacao_Remessa_Aprovacao WHERE Id IN @ids
""", new { ids }, tx);
    await tx.CommitAsync();
    return rows.Count;
}

static void PrintUsage()
{
    Console.WriteLine("""
Uso: NotificacaoRemessaBackfill --dia yyyyMMdd [--raiz E:\ENTRADA\ENVIOS_HAPVIDA] [--dry-run] [--purge]
     NotificacaoRemessaBackfill --migrate-paths [--dry-run]

Reprocessa split + SQL portal para NT_* ja baixados (sem reconfirmar na API Hapvida).
--purge remove do portal remessas ligadas a pasta do dia (nao apaga arquivos no disco).
Exemplo:
  dotnet run --project Tools\NotificacaoRemessaBackfill -- --dia 20260921
  dotnet run --project Tools\NotificacaoRemessaBackfill -- --dia 20260921 --purge --dry-run
""");
}
