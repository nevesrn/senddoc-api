using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

var cfg = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
    .AddJsonFile("appsettings.local.json", optional: true, reloadOnChange: true)
    .AddEnvironmentVariables()
    .Build();

var monitor = MonitorOptions.From(cfg);
Directory.CreateDirectory(monitor.InputPath);
Directory.CreateDirectory(monitor.ProcessedPath);
Directory.CreateDirectory(monitor.ErrorPath);

Console.WriteLine($"Monitor WhatsApp iniciado em {monitor.InputPath}");
Console.WriteLine("Formato esperado: codigo;telefone");

using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(2, monitor.PollSeconds)));
do
{
    await ProcessPendingFilesAsync(cfg, monitor);
}
while (await timer.WaitForNextTickAsync());

static async Task ProcessPendingFilesAsync(IConfiguration cfg, MonitorOptions monitor)
{
    var files = Directory
        .EnumerateFiles(monitor.InputPath, "*.*", SearchOption.TopDirectoryOnly)
        .Where(x =>
        {
            var ext = Path.GetExtension(x);
            return ext.Equals(".csv", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".txt", StringComparison.OrdinalIgnoreCase);
        })
        .OrderBy(File.GetCreationTimeUtc)
        .ToList();

    foreach (var file in files)
    {
        try
        {
            await ProcessFileAsync(file, cfg, monitor);
            MoveFile(file, monitor.ProcessedPath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Falha em {Path.GetFileName(file)}: {ex.Message}");
            await File.WriteAllTextAsync(
                Path.Combine(monitor.ErrorPath, Path.GetFileNameWithoutExtension(file) + ".erro.txt"),
                ex.ToString(),
                Encoding.UTF8);
            MoveFile(file, monitor.ErrorPath);
        }
    }
}

static async Task ProcessFileAsync(string file, IConfiguration cfg, MonitorOptions monitor)
{
    var lines = await File.ReadAllLinesAsync(file, Encoding.UTF8);
    var processed = 0;
    var failed = 0;
    var lineNumber = 0;
    var errors = new List<string>();

    foreach (var rawLine in lines)
    {
        lineNumber++;
        var line = rawLine.Trim();
        if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#", StringComparison.Ordinal))
            continue;

        var parts = line.Split(';', StringSplitOptions.TrimEntries);
        if (parts.Length >= 2 && IsHeaderLine(parts[0], parts[1]))
            continue;

        try
        {
            if (parts.Length < 2)
                throw new InvalidOperationException($"Linha invalida: {line}");

            var codigo = NormalizeCodigo(parts[0]);
            var telefone = NormalizeBrazilPhone(parts[1]);

            await StartWhatsAppFlowAsync(cfg, codigo, telefone);
            processed++;
        }
        catch (Exception ex)
        {
            failed++;
            var msg = $"Linha {lineNumber}: {line} | {ex.Message}";
            errors.Add(msg + Environment.NewLine + ex);
            Console.Error.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}");
        }

        if (monitor.SendDelaySeconds > 0)
        {
            Console.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Aguardando {monitor.SendDelaySeconds}s antes do proximo envio...");
            await Task.Delay(TimeSpan.FromSeconds(monitor.SendDelaySeconds));
        }
    }

    if (errors.Count > 0)
    {
        var errorFile = Path.Combine(
            monitor.ErrorPath,
            Path.GetFileNameWithoutExtension(file) + $"_{DateTime.Now:yyyyMMddHHmmssfff}.linhas_erro.txt");
        await File.WriteAllTextAsync(errorFile, string.Join(Environment.NewLine + Environment.NewLine, errors), Encoding.UTF8);
    }

    Console.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {Path.GetFileName(file)} processado: {processed} envio(s), {failed} falha(s).");
}

static async Task StartWhatsAppFlowAsync(IConfiguration cfg, string codigo, string telefone)
{
    var connStr = cfg.GetConnectionString("DefaultConnection");
    if (string.IsNullOrWhiteSpace(connStr))
        throw new InvalidOperationException("ConnectionStrings:DefaultConnection nao configurada.");

    await using var conn = new SqlConnection(connStr);
    var registro = await conn.QueryFirstOrDefaultAsync<ComunicadoRow>(@"
SELECT TOP 1
    RegistroId,
    Codigo,
    NomeOperadora,
    NomeEmpresa,
    Email,
    XIdMessage
FROM dbo.ComunicadoEspecial_Registro WITH (NOLOCK)
WHERE Codigo = @Codigo;",
        new { Codigo = codigo });

    if (registro is null)
        throw new InvalidOperationException($"Codigo nao encontrado em ComunicadoEspecial_Registro: {codigo}");

    var body = BuildConsentMessage(registro.NomeOperadora);
    var sendResult = await SendEvolutionTextAsync(cfg, telefone, body);
    var providerId = !string.IsNullOrWhiteSpace(sendResult.MessageId)
        ? sendResult.MessageId
        : $"evolution:{Guid.NewGuid():N}";

    await conn.ExecuteAsync(@"
UPDATE dbo.ComunicadoEspecial_Registro
   SET TelefoneWhatsapp = @TelefoneWhatsapp,
       UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;

IF EXISTS (SELECT 1 FROM dbo.ComunicadoEspecial_WhatsAppFluxo WHERE RegistroId = @RegistroId)
BEGIN
    UPDATE dbo.ComunicadoEspecial_WhatsAppFluxo
       SET TelefoneWhatsapp = @TelefoneWhatsapp,
           ConsentStatus = 'Pending',
           Step = 'consent_requested',
           LastProviderId = @ProviderId,
           AcceptedAt = NULL,
           RejectedAt = NULL,
           UpdatedAt = SYSUTCDATETIME()
     WHERE RegistroId = @RegistroId;
END
ELSE
BEGIN
    INSERT INTO dbo.ComunicadoEspecial_WhatsAppFluxo
        (RegistroId, TelefoneWhatsapp, ConsentStatus, Step, LastProviderId, CreatedAt, UpdatedAt)
    VALUES
        (@RegistroId, @TelefoneWhatsapp, 'Pending', 'consent_requested', @ProviderId, SYSUTCDATETIME(), SYSUTCDATETIME());
END

IF EXISTS (SELECT 1 FROM dbo.WhatsAppMessage WHERE ProviderMessageSid = @ProviderId)
BEGIN
    UPDATE dbo.WhatsAppMessage
       SET EmailXIdMessage = COALESCE(@EmailXIdMessage, EmailXIdMessage),
           ReferenceId = @ReferenceId,
           ToPhoneNumber = @TelefoneWhatsapp,
           FromPhoneNumber = @FromPhoneNumber,
           Body = @Body,
           Direction = 'outbound_evolution_consent',
           ProviderStatus = @ProviderStatus,
           RawResponse = @RawResponse,
           UpdatedAtUtc = SYSUTCDATETIME(),
           SentAtUtc = COALESCE(SentAtUtc, SYSUTCDATETIME())
     WHERE ProviderMessageSid = @ProviderId;
END
ELSE
BEGIN
    INSERT INTO dbo.WhatsAppMessage
    (
        EmailXIdMessage,
        ReferenceId,
        ToPhoneNumber,
        FromPhoneNumber,
        Body,
        Direction,
        ProviderMessageSid,
        ProviderStatus,
        RawResponse,
        CreatedAtUtc,
        UpdatedAtUtc,
        SentAtUtc
    )
    VALUES
    (
        @EmailXIdMessage,
        @ReferenceId,
        @TelefoneWhatsapp,
        @FromPhoneNumber,
        @Body,
        'outbound_evolution_consent',
        @ProviderId,
        @ProviderStatus,
        @RawResponse,
        SYSUTCDATETIME(),
        SYSUTCDATETIME(),
        SYSUTCDATETIME()
    );
END

INSERT INTO dbo.WhatsAppWebhookEvent
    (EventType, ProviderMessageSid, SignatureValid, Payload, CreatedAtUtc)
VALUES
    ('evolution_consent_requested', @ProviderId, 1, @RawResponse, SYSUTCDATETIME());

INSERT INTO dbo.ComunicadoEspecial_Evento
    (RegistroId, EventType, EventAt, ProviderId, RawJson, CreatedAt)
VALUES
    (@RegistroId, 'whatsapp_consent_requested', SYSUTCDATETIME(), @ProviderId, @RawResponse, SYSUTCDATETIME());

UPDATE dbo.ComunicadoEspecial_Registro
   SET LastEventAt = SYSUTCDATETIME(),
       UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;",
        new
        {
            registro.RegistroId,
            TelefoneWhatsapp = telefone,
            EmailXIdMessage = registro.XIdMessage,
            ReferenceId = registro.RegistroId.ToString(CultureInfo.InvariantCulture),
            FromPhoneNumber = cfg["Evolution:Instance"],
            Body = body,
            ProviderId = providerId,
            ProviderStatus = sendResult.Status,
            RawResponse = sendResult.RawResponse
        });

    Console.WriteLine($"Codigo {codigo} iniciado para {telefone}. RegistroId={registro.RegistroId}, ProviderId={providerId}");
}

static string BuildConsentMessage(string? nomeOperadora)
{
    var operadora = string.IsNullOrWhiteSpace(nomeOperadora) ? "Hapvida" : nomeOperadora.Trim();
    return $@"Ola!

A {operadora} tem um comunicado importante para voce.

Para que possamos dar continuidade e compartilhar os detalhes, por favor, responda a esta mensagem com ACEITO, autorizando o envio das informacoes.

Se nao autorizar, responda NAO ACEITO.

Ficamos no aguardo!";
}

static async Task<EvolutionSendResult> SendEvolutionTextAsync(IConfiguration cfg, string telefone, string body)
{
    var baseUrl = cfg["Evolution:BaseUrl"]?.TrimEnd('/');
    var apiKey = cfg["Evolution:ApiKey"];
    var instance = cfg["Evolution:Instance"];

    if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(instance))
        throw new InvalidOperationException("Evolution API nao configurada. Verifique BaseUrl, ApiKey e Instance.");

    using var client = new HttpClient();
    using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/message/sendText/{Uri.EscapeDataString(instance)}");
    request.Headers.TryAddWithoutValidation("apikey", apiKey);
    request.Content = new StringContent(JsonSerializer.Serialize(new
    {
        number = telefone,
        text = body
    }), Encoding.UTF8, "application/json");

    using var response = await client.SendAsync(request);
    var content = await response.Content.ReadAsStringAsync();
    if (!response.IsSuccessStatusCode)
        throw new InvalidOperationException($"Evolution API retornou {(int)response.StatusCode}: {content}");

    return new EvolutionSendResult(TryReadMessageId(content), "sent", content);
}

static async Task<EvolutionSendResult> SendEvolutionButtonsAsync(IConfiguration cfg, string telefone, string body)
{
    var baseUrl = cfg["Evolution:BaseUrl"]?.TrimEnd('/');
    var apiKey = cfg["Evolution:ApiKey"];
    var instance = cfg["Evolution:Instance"];

    if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(instance))
        throw new InvalidOperationException("Evolution API nao configurada. Verifique BaseUrl, ApiKey e Instance.");

    using var client = new HttpClient();
    using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/message/sendButtons/{Uri.EscapeDataString(instance)}");
    request.Headers.TryAddWithoutValidation("apikey", apiKey);
    request.Content = new StringContent(JsonSerializer.Serialize(new
    {
        number = telefone,
        title = "Comunicado importante",
        description = body,
        footer = "Selecione uma opcao",
        buttons = new[]
        {
            new { type = "reply", displayText = "Aceito", id = "ACEITO" },
            new { type = "reply", displayText = "Nao Aceito", id = "NAO_ACEITO" }
        }
    }), Encoding.UTF8, "application/json");

    using var response = await client.SendAsync(request);
    var content = await response.Content.ReadAsStringAsync();
    if (!response.IsSuccessStatusCode)
        throw new InvalidOperationException($"Evolution API retornou {(int)response.StatusCode}: {content}");

    return new EvolutionSendResult(TryReadMessageId(content), "sent", content);
}

static async Task<EvolutionSendResult> SendEvolutionListAsync(IConfiguration cfg, string telefone, string body)
{
    var baseUrl = cfg["Evolution:BaseUrl"]?.TrimEnd('/');
    var apiKey = cfg["Evolution:ApiKey"];
    var instance = cfg["Evolution:Instance"];

    if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(instance))
        throw new InvalidOperationException("Evolution API nao configurada. Verifique BaseUrl, ApiKey e Instance.");

    using var client = new HttpClient();
    using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/message/sendList/{Uri.EscapeDataString(instance)}");
    request.Headers.TryAddWithoutValidation("apikey", apiKey);
    request.Content = new StringContent(JsonSerializer.Serialize(new
    {
        number = telefone,
        title = "Comunicado importante",
        description = body,
        buttonText = "Responder",
        footerText = "Selecione uma opcao",
        sections = new[]
        {
            new
            {
                title = "Escolha uma opcao",
                rows = new[]
                {
                    new { title = "ACEITO", description = "Autorizo o envio das informacoes", rowId = "ACEITO" },
                    new { title = "NAO ACEITO", description = "Nao autorizo o envio por WhatsApp", rowId = "NAO_ACEITO" }
                }
            }
        }
    }), Encoding.UTF8, "application/json");

    using var response = await client.SendAsync(request);
    var content = await response.Content.ReadAsStringAsync();
    if (!response.IsSuccessStatusCode)
        throw new InvalidOperationException($"Evolution API retornou {(int)response.StatusCode}: {content}");

    return new EvolutionSendResult(TryReadMessageId(content), "sent", content);
}

static async Task<EvolutionSendResult> SendEvolutionPollAsync(IConfiguration cfg, string telefone)
{
    var baseUrl = cfg["Evolution:BaseUrl"]?.TrimEnd('/');
    var apiKey = cfg["Evolution:ApiKey"];
    var instance = cfg["Evolution:Instance"];

    if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(instance))
        throw new InvalidOperationException("Evolution API nao configurada. Verifique BaseUrl, ApiKey e Instance.");

    using var client = new HttpClient();
    using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/message/sendPoll/{Uri.EscapeDataString(instance)}");
    request.Headers.TryAddWithoutValidation("apikey", apiKey);
    request.Content = new StringContent(JsonSerializer.Serialize(new
    {
        number = telefone,
        name = "Selecione uma opcao",
        selectableCount = 1,
        values = new[] { "ACEITO", "NAO ACEITO" }
    }), Encoding.UTF8, "application/json");

    using var response = await client.SendAsync(request);
    var content = await response.Content.ReadAsStringAsync();
    if (!response.IsSuccessStatusCode)
        throw new InvalidOperationException($"Evolution API retornou {(int)response.StatusCode}: {content}");

    return new EvolutionSendResult(TryReadMessageId(content), "sent", content);
}

static bool IsHeaderLine(string first, string second)
{
    return first.Equals("codigo", StringComparison.OrdinalIgnoreCase) &&
           second.Equals("telefone", StringComparison.OrdinalIgnoreCase);
}
static string NormalizeCodigo(string value)
{
    var codigo = (value ?? string.Empty).Trim();
    if (codigo.StartsWith("CRH", StringComparison.OrdinalIgnoreCase) && codigo.Length > 3)
        codigo = codigo[3..];

    if (codigo.Length != 32 || !codigo.All(Uri.IsHexDigit))
        throw new InvalidOperationException($"Codigo hash invalido: {value}");

    return codigo.ToLowerInvariant();
}

static string NormalizeBrazilPhone(string value)
{
    var digits = new string((value ?? string.Empty).Where(char.IsDigit).ToArray());
    if (digits.Length < 10)
        throw new InvalidOperationException($"Telefone deve conter DDD e numero: {value}");

    return digits.StartsWith("55", StringComparison.Ordinal) ? digits : "55" + digits;
}

static string? TryReadMessageId(string json)
{
    try
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("key", out var key) && key.TryGetProperty("id", out var keyId))
            return keyId.GetString();

        if (root.TryGetProperty("message", out var message) &&
            message.TryGetProperty("key", out var messageKey) &&
            messageKey.TryGetProperty("id", out var messageKeyId))
            return messageKeyId.GetString();

        if (root.TryGetProperty("id", out var id))
            return id.GetString();
    }
    catch
    {
        return null;
    }

    return null;
}

static void MoveFile(string source, string targetDirectory)
{
    if (!File.Exists(source))
        return;

    Directory.CreateDirectory(targetDirectory);
    var target = Path.Combine(
        targetDirectory,
        $"{Path.GetFileNameWithoutExtension(source)}_{DateTime.Now:yyyyMMddHHmmssfff}{Path.GetExtension(source)}");
    File.Move(source, target, overwrite: false);
}

sealed record MonitorOptions(string InputPath, string ProcessedPath, string ErrorPath, int PollSeconds, int SendDelaySeconds)
{
    public static MonitorOptions From(IConfiguration cfg)
    {
        var input = cfg["Monitor:InputPath"] ?? @"C:\ENTRADA\LOG\WhatsAppEnvios";
        return new MonitorOptions(
            input,
            cfg["Monitor:ProcessedPath"] ?? Path.Combine(input, "processados"),
            cfg["Monitor:ErrorPath"] ?? Path.Combine(input, "erros"),
            int.TryParse(cfg["Monitor:PollSeconds"], out var seconds) ? seconds : 10,
            int.TryParse(cfg["Monitor:SendDelaySeconds"], out var delaySeconds) ? Math.Max(0, delaySeconds) : 0);
    }
}

sealed record ComunicadoRow(long RegistroId, string Codigo, string? NomeOperadora, string? NomeEmpresa, string? Email, string? XIdMessage);
sealed record EvolutionSendResult(string? MessageId, string Status, string RawResponse);



