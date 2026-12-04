using System.Globalization;

using System.Text;

using Dapper;

using Microsoft.Data.SqlClient;

using Microsoft.Extensions.Configuration;

using Microsoft.Extensions.DependencyInjection;

using Microsoft.Extensions.Logging;

using SendDoc.Api.Services;

using SendDoc.Api.Services.HapvidaBoletos;
using SendDoc.Api.Services.HapvidaNotificacao;



var argsMap = ParseArgs(args);

var nome = argsMap.GetValueOrDefault("nome") ?? argsMap.GetValueOrDefault("n");

var arquivoIdArg = argsMap.GetValueOrDefault("arquivo-id") ?? argsMap.GetValueOrDefault("id");

var outDir = argsMap.GetValueOrDefault("out")

    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

var skipHapvida = argsMap.ContainsKey("skip-hapvida");
var uploadLocal = argsMap.GetValueOrDefault("upload-local");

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

    Console.Error.WriteLine("DefaultConnection ausente.");

    return 1;

}



int arquivoId;

if (!string.IsNullOrWhiteSpace(arquivoIdArg))

{

    if (!int.TryParse(arquivoIdArg, NumberStyles.None, CultureInfo.InvariantCulture, out arquivoId))

    {

        Console.Error.WriteLine("arquivo-id invalido.");

        return 1;

    }

}

else if (string.IsNullOrWhiteSpace(nome))

{

    PrintUsage();

    return 1;

}

else

{

    await using var cnLookup = new SqlConnection(cs);

    arquivoId = await cnLookup.ExecuteScalarAsync<int>(@"

SELECT TOP 1 ea.Arquivo_Id
  FROM dbo.Email_Arquivo ea WITH (NOLOCK)
 WHERE ea.Arquivo_Nome = @nome OR ea.Arquivo_Nome LIKE @like
 ORDER BY CASE WHEN ea.Arquivo_Nome = @nome THEN 0 ELSE 1 END, ea.Arquivo_Id DESC;",

        new { nome = nome.Trim(), like = "%" + nome.Trim() + "%" });

    if (arquivoId <= 0)

    {

        Console.Error.WriteLine("Arquivo nao encontrado: " + nome);

        return 2;

    }

}



var services = new ServiceCollection();

services.AddLogging(b => b.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning));

services.AddSingleton<IConfiguration>(config);

services.AddSingleton<AzureBlobService>();

services.AddSingleton<AzureFileShareService>();

services.AddSingleton<CompositeCertificateStorageService>();

services.AddSingleton<IAzureBlobService>(sp => sp.GetRequiredService<CompositeCertificateStorageService>());

services.AddHttpClient<IHapvidaGraficaClient, HapvidaGraficaClient>();

services.Configure<NotificacaoIn11HapvidaOptions>(
    config.GetSection(NotificacaoIn11HapvidaOptions.SectionName));
services.AddSingleton<INotificacaoIn11HapvidaService, NotificacaoIn11HapvidaService>();



await using var sp = services.BuildServiceProvider();

var fileSvc = sp.GetRequiredService<IAzureBlobService>();

var in11HapvidaSvc = sp.GetRequiredService<INotificacaoIn11HapvidaService>();



await using var cn = new SqlConnection(cs);

await cn.OpenAsync();



var batch = await cn.QueryFirstOrDefaultAsync<BatchRow>(@"

SELECT TOP 1 b.BatchId, b.Arquivo_Nome, b.Status, b.In11FilePath

FROM dbo.Notificacao_Resend_Batch b WITH (NOLOCK)

WHERE b.Arquivo_Id = @arquivoId

ORDER BY b.BatchId DESC;",

    new { arquivoId });



if (batch is null)

{

    Console.Error.WriteLine($"Lote de reenvio nao encontrado (Arquivo_Id={arquivoId}).");

    return 3;

}

if (!string.IsNullOrWhiteSpace(uploadLocal))
{
    if (!File.Exists(uploadLocal))
    {
        Console.Error.WriteLine("Arquivo local nao encontrado: " + uploadLocal);
        return 8;
    }

    var folderUp = CertificateStoragePaths.ExtractOriginalNotificationFolderName(batch.Arquivo_Nome ?? nome);
    if (string.IsNullOrWhiteSpace(folderUp))
    {
        Console.Error.WriteLine("Pasta IN11 nao identificada.");
        return 5;
    }

    var fileNameUp = $"{folderUp.Trim()}_IN11.TXT";
    var in11PathUp = NotificacaoIn11DownloadService.NormalizeIn11Path(batch.In11FilePath, folderUp, fileNameUp);
    var bytesUp = await File.ReadAllBytesAsync(uploadLocal);
    await fileSvc.UploadAsync(in11PathUp, bytesUp, CancellationToken.None);
    await cn.ExecuteAsync(@"
UPDATE dbo.Notificacao_Resend_Batch
   SET Status = 'In11Generated', In11FilePath = @in11Path, UpdatedAt = SYSUTCDATETIME()
 WHERE BatchId = @batchId;",
        new { batchId = batch.BatchId, in11Path = in11PathUp });
    Console.WriteLine($"Upload OK: {in11PathUp} ({bytesUp.Length:N0} bytes)");
    return 0;
}

var batchStatus = batch.Status ?? "";

if (!string.Equals(batchStatus, "In11Ready", StringComparison.OrdinalIgnoreCase) &&

    !string.Equals(batchStatus, "In11Generated", StringComparison.OrdinalIgnoreCase))

{

    Console.Error.WriteLine($"IN11 nao liberado. Status atual: {batchStatus}");

    return 4;

}



var arquivoNome = batch.Arquivo_Nome ?? "";

var folderName = CertificateStoragePaths.ExtractOriginalNotificationFolderName(arquivoNome);

if (string.IsNullOrWhiteSpace(folderName))

{

    Console.Error.WriteLine("Pasta IN11 nao identificada para: " + arquivoNome);

    return 5;

}



Console.WriteLine($"Arquivo_Id={arquivoId} BatchId={batch.BatchId} folder={folderName}");



var rows = (await cn.QueryAsync<string>(@"

SELECT DISTINCT src.X_Id_Message

FROM (

    SELECT e.X_Id_Message

    FROM dbo.Emails e WITH (NOLOCK)

    WHERE e.Arquivo_id = @arquivoId

      AND (

            NULLIF(LTRIM(RTRIM(e.Produto)), '') = 'Notificacao'

         OR LEFT(LTRIM(RTRIM(e.X_Id_Message)), 1) = 'N'

      )

      AND (e.StatusEnvio = 11 OR e.StatusEnvio BETWEEN 21 AND 29)



    UNION



    SELECT i.X_Id_Message

    FROM dbo.Notificacao_Resend_Item i WITH (NOLOCK)

    LEFT JOIN dbo.Emails e WITH (NOLOCK) ON e.X_Id_Message = i.X_Id_Message AND e.dtVencimento = i.dtVencimento

    WHERE i.BatchId = @batchId

      AND (

            (i.Status = 'Queued' AND (COALESCE(i.FinalStatus, e.StatusEnvio, i.StatusCurrent) = 11 OR COALESCE(i.FinalStatus, e.StatusEnvio, i.StatusCurrent) BETWEEN 21 AND 29))

         OR (i.Status = 'Skipped' AND (i.StatusOriginal = 11 OR i.StatusOriginal BETWEEN 21 AND 29))

         OR (i.Status NOT IN ('Queued', 'Skipped') AND (COALESCE(i.FinalStatus, e.StatusEnvio, i.StatusCurrent, i.StatusOriginal) = 11 OR COALESCE(i.FinalStatus, e.StatusEnvio, i.StatusCurrent, i.StatusOriginal) BETWEEN 21 AND 29))

      )

) src

ORDER BY src.X_Id_Message;",

    new { batchId = batch.BatchId, arquivoId },

    commandTimeout: 120)).ToList();



if (rows.Count == 0)

{

    Console.Error.WriteLine("Nenhuma notificacao em insucesso/processada para IN11.");

    return 6;

}



Console.WriteLine($"Notificacoes elegiveis: {rows.Count}");



var output = new MemoryStream();

var missing = new List<string>();

var wroteAny = false;

var writtenXIds = new List<string>();



foreach (var xIdRaw in rows)

{

    var xId = (xIdRaw ?? "").Trim();

    if (string.IsNullOrWhiteSpace(xId))

        continue;



    var path = $"/IN11/{folderName}/{xId}.TXT";

    await using var input = await fileSvc.TryDownloadAsync(path, CancellationToken.None);

    if (input is null)

    {

        missing.Add(path);

        continue;

    }



    await using var normalized = new MemoryStream();

    await input.CopyToAsync(normalized);

    var bytes = normalized.ToArray();

    var length = bytes.Length;

    while (length > 0 && (bytes[length - 1] == (byte)'\r' || bytes[length - 1] == (byte)'\n'))

        length--;



    if (length == 0)

        continue;



    if (wroteAny)

    {

        output.WriteByte((byte)'\r');

        output.WriteByte((byte)'\n');

    }



    await output.WriteAsync(bytes.AsMemory(0, length));

    wroteAny = true;

    writtenXIds.Add(xId);

}



if (output.Length == 0)

{

    Console.Error.WriteLine("Nenhum TXT IN11 no storage. Missing: " + missing.Count);

    foreach (var m in missing.Take(20))

        Console.Error.WriteLine("  " + m);

    return 7;

}



Directory.CreateDirectory(outDir);

var fileName = $"{folderName}_IN11.TXT";

var localPath = Path.Combine(outDir, fileName);

var content = output.ToArray();
await File.WriteAllBytesAsync(localPath, content);

var in11Path = $"/IN11/{folderName}/{fileName}";
await fileSvc.UploadAsync(in11Path, content, CancellationToken.None);
Console.WriteLine("IN11 publicado no storage: " + in11Path);

await cn.ExecuteAsync(@"

UPDATE dbo.Notificacao_Resend_Batch

   SET Status = 'In11Generated',

       In11FilePath = @in11Path,

       UpdatedAt = SYSUTCDATETIME()

 WHERE BatchId = @batchId;",

    new { batchId = batch.BatchId, in11Path });



Console.WriteLine($"IN11 gravado: {localPath} ({output.Length:N0} bytes, linhas={writtenXIds.Count})");

if (missing.Count > 0)

    Console.WriteLine($"Aviso: {missing.Count} TXT ausente(s) no storage.");



if (!skipHapvida)

{

    var queued = await in11HapvidaSvc.EnqueueAsync(

        writtenXIds, arquivoId, batch.BatchId, "CliIn11Download", CancellationToken.None);

    Console.WriteLine($"Fila Hapvida: {queued} novo(s) enfileirado(s). Processando pendentes deste lote...");



    var hapvida = sp.GetRequiredService<IHapvidaGraficaClient>();

    if (!hapvida.IsConfigured)

        Console.WriteLine("HapvidaGrafica nao configurada — use NotificacaoIn11HapvidaBackfill --process-only depois.");



    var sent = 0;

    var err = 0;

    foreach (var xId in writtenXIds)

    {

        if (!NotificacaoIn11HapvidaService.TryParseNuNotificacao(xId, out var nu))

            continue;



        var pending = await cn.QueryFirstOrDefaultAsync<long?>(@"

SELECT Id FROM dbo.Notificacao_In11_Hapvida_Evento

 WHERE NuNotificacao = @nu AND Status = N'Pending';", new { nu });

        if (pending is null)

            continue;



        try

        {

            var cdEvento = config.GetValue("NotificacaoIn11Hapvida:CdEvento", 5);

            var result = await hapvida.IncluiNotificacaoAsync(cdEvento, nu, CancellationToken.None);

            if (result.IsSuccess)

            {

                sent++;

                await cn.ExecuteAsync(@"

UPDATE dbo.Notificacao_In11_Hapvida_Evento

   SET Status = N'Sent', Attempts = Attempts + 1, HttpStatus = @http, ResponseText = @resp, SentAt = SYSUTCDATETIME()

 WHERE Id = @id;",

                    new { id = pending.Value, http = result.HttpStatus, resp = Trunc(result.Raw) });

            }

            else

            {

                err++;

                await cn.ExecuteAsync(@"

UPDATE dbo.Notificacao_In11_Hapvida_Evento

   SET Attempts = Attempts + 1, HttpStatus = @http, ResponseText = @resp,

       Status = CASE WHEN Attempts + 1 >= 5 THEN N'Error' ELSE N'Pending' END

 WHERE Id = @id;",

                    new { id = pending.Value, http = result.HttpStatus, resp = Trunc(result.Raw ?? result.Mensagem) });

                Console.WriteLine($"[Hapvida ERRO] {xId} HTTP {result.HttpStatus}");

            }



            await Task.Delay(config.GetValue("NotificacaoIn11Hapvida:MinIntervalMs", 500));

        }

        catch (Exception ex)

        {

            err++;

            Console.WriteLine($"[Hapvida EX] {xId} {ex.Message}");

        }

    }



    Console.WriteLine($"Hapvida cd_evento=5 (carta): enviados={sent} erros={err} (deste IN11)");

}



return 0;



static string Trunc(string? s) => string.IsNullOrEmpty(s) ? "" : (s.Length <= 3900 ? s : s[..3900]);



static Dictionary<string, string> ParseArgs(string[] argv)

{

    var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    for (var i = 0; i < argv.Length; i++)

    {

        var a = argv[i];

        if (!a.StartsWith("--", StringComparison.Ordinal))

            continue;

        var key = a[2..];

        if (i + 1 < argv.Length && !argv[i + 1].StartsWith("--", StringComparison.Ordinal))

            map[key] = argv[++i];

        else

            map[key] = "1";

    }

    return map;

}



static void PrintUsage()

{

    Console.WriteLine("""

Uso: NotificacaoIn11Download --nome NT.HP....TXT_EMAIL.TXT [--out C:\pasta] [--skip-hapvida]

     NotificacaoIn11Download --arquivo-id 12345 [--out C:\pasta]

Baixa IN11 do blob (insucessos StatusEnvio 11/21-29) e enfileira/envia incluiNotificacao Hapvida.

""");

}



sealed class BatchRow

{

    public long BatchId { get; init; }

    public string? Arquivo_Nome { get; init; }

    public string? Status { get; init; }

    public string? In11FilePath { get; init; }

}


