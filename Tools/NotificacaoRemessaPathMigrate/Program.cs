using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

var dryRun = args.Any(a => string.Equals(a, "--dry-run", StringComparison.OrdinalIgnoreCase));
var nuList = new[]
{
    "318582", "318581", "318580", "318579", "318578", "318577", "318576", "318575",
    "318571", "318570", "318569", "318568", "318567", "318566"
};

var apiRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
var cfg = new ConfigurationBuilder()
    .SetBasePath(apiRoot)
    .AddJsonFile("appsettings.json", optional: true)
    .AddJsonFile("appsettings.local.json", optional: true)
    .Build();

var cs = Environment.GetEnvironmentVariable("SENDDOC_CONNECTION_STRING")
         ?? cfg.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(cs))
{
    Console.Error.WriteLine("DefaultConnection ausente.");
    return 1;
}

const string oldPrefix = @"F:\ENTRADA\ENVIOS_HAPVIDA\";
const string newPrefix = @"E:\ENTRADA\ENVIOS_HAPVIDA\";

string? MigratePath(string? p)
{
    if (string.IsNullOrWhiteSpace(p)) return p;
    var s = p.Trim().Replace('/', '\\');
    if (s.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
    {
        var tail = s[oldPrefix.Length..];
        tail = tail.Replace("DOWNLOADS\\", "Downloads\\", StringComparison.OrdinalIgnoreCase);
        return newPrefix + tail;
    }

    if (s.StartsWith(@"\\192.168.18.115\entrada2\ENVIOS_HAPVIDA\", StringComparison.OrdinalIgnoreCase))
    {
        var tail = s[@"\\192.168.18.115\entrada2\ENVIOS_HAPVIDA\".Length..];
        tail = tail.Replace("DOWNLOADS\\", "Downloads\\", StringComparison.OrdinalIgnoreCase);
        return newPrefix + tail;
    }

    return null;
}

await using var cn = new SqlConnection(cs);
await cn.OpenAsync();

var @in = string.Join(",", nuList.Select((_, i) => "@n" + i));
await using var sel = new SqlCommand($@"
SELECT r.Id, r.NuRemessa, r.NuArquivo, r.StatusPortal,
       r.CaminhoPipelineBase, r.CaminhoRecebido
  FROM dbo.Notificacao_Remessa_Aprovacao r WITH (NOLOCK)
 WHERE r.NuRemessa IN ({@in})
   AND r.StatusPortal IN (N'AguardandoAprovacao', N'EmConferencia')
 ORDER BY r.NuRemessa DESC, r.NuArquivo", cn) { CommandTimeout = 60 };
for (var i = 0; i < nuList.Length; i++)
    sel.Parameters.AddWithValue("@n" + i, nuList[i]);

var rows = new List<(long Id, string NuR, string NuA, string St, string? Pipe, string? Rec)>();
await using (var rd = await sel.ExecuteReaderAsync())
{
    while (await rd.ReadAsync())
    {
        rows.Add((
            rd.GetInt64(0),
            rd.GetString(1),
            rd.GetString(2),
            rd.GetString(3),
            rd.IsDBNull(4) ? null : rd.GetString(4),
            rd.IsDBNull(5) ? null : rd.GetString(5)));
    }
}

Console.WriteLine($"Remessas encontradas: {rows.Count} | dryRun={dryRun}");
var updated = 0;
var skipped = 0;

foreach (var row in rows)
{
    var newPipe = MigratePath(row.Pipe) ?? row.Pipe;
    var newRec = MigratePath(row.Rec) ?? row.Rec;
  var pipeChanged = !string.Equals(row.Pipe, newPipe, StringComparison.OrdinalIgnoreCase);
    var recChanged = !string.Equals(row.Rec, newRec, StringComparison.OrdinalIgnoreCase);

    Console.WriteLine($"{row.NuR}/{row.NuA} [{row.St}]");
    if (pipeChanged)
        Console.WriteLine($"  Pipeline: {row.Pipe} -> {newPipe}");
    if (recChanged)
        Console.WriteLine($"  Recebido: {row.Rec} -> {newRec}");

    if (!pipeChanged && !recChanged)
    {
        skipped++;
        continue;
    }

    if (!dryRun)
    {
        await using var upd = new SqlCommand(@"
UPDATE dbo.Notificacao_Remessa_Aprovacao
   SET CaminhoPipelineBase = @pipe,
       CaminhoRecebido = @rec,
       MensagemStatus = COALESCE(MensagemStatus, N'') + N' | Caminhos migrados F:115 -> E:101 Downloads (manual).'
 WHERE Id = @Id", cn);
        upd.Parameters.AddWithValue("@Id", row.Id);
        upd.Parameters.AddWithValue("@pipe", (object?)newPipe ?? DBNull.Value);
        upd.Parameters.AddWithValue("@rec", (object?)newRec ?? DBNull.Value);
        await upd.ExecuteNonQueryAsync();
    }

    await using var selArq = new SqlCommand(@"
SELECT Id, CaminhoArquivo FROM dbo.Notificacao_Remessa_Arquivo WHERE RemessaId = @Id", cn);
    selArq.Parameters.AddWithValue("@Id", row.Id);
    await using var rda = await selArq.ExecuteReaderAsync();
    var arquivos = new List<(long Aid, string? Path)>();
    while (await rda.ReadAsync())
        arquivos.Add((rda.GetInt64(0), rda.IsDBNull(1) ? null : rda.GetString(1)));
    await rda.CloseAsync();

    foreach (var (aid, path) in arquivos)
    {
        var np = MigratePath(path);
        if (np is null || string.Equals(path, np, StringComparison.OrdinalIgnoreCase)) continue;
        Console.WriteLine($"  Arquivo: {path} -> {np}");
        if (!dryRun)
        {
            await using var u2 = new SqlCommand(
                "UPDATE dbo.Notificacao_Remessa_Arquivo SET CaminhoArquivo = @p WHERE Id = @Id", cn);
            u2.Parameters.AddWithValue("@Id", aid);
            u2.Parameters.AddWithValue("@p", np);
            await u2.ExecuteNonQueryAsync();
        }
    }

    updated++;
}

Console.WriteLine($"Concluido: atualizadas={updated} sem mudanca={skipped}");
return 0;
