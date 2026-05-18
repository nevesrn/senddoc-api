using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Text;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.Data.SqlClient;
using Dapper;
using System.Text.Json;
using SendGrid;
using SendGrid.Helpers.Mail;
using System.Data;
using Microsoft.OpenApi.Models;
using SendDoc.Api.Services;
using Microsoft.AspNetCore.Http.Extensions;
using System.Security.Cryptography;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

using iText.Kernel.Pdf;
var builder = WebApplication.CreateBuilder(args);
// Registra apenas um scheduler para evitar concorrÃªncia dupla
// builder.Services.AddHostedService<AggregationWorker>(); // desativado: Scheduler jÃ¡ executa incremental/full
builder.Services.AddHostedService<AggregationScheduler>();

// Local
//builder.Services.AddCors(options =>
//{
//    options.AddPolicy("AllowFrontend", policy =>
//    {
//        policy
//            .WithOrigins("http://10.100.100.12:5173")
//            .AllowAnyHeader()
//            .AllowAnyMethod()
//            .AllowCredentials();
//    });
//});

// Servidor
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        policy
           .WithOrigins(
            "https://SEU-FRONT.azurewebsites.net",  // frontend prod
            "http://10.100.100.12:5173"                 // dev
             )
            .AllowAnyHeader()
            .AllowAnyMethod();
    });
});

var jwtKey = "k!w3@r#n5p2D7x8L6c9T0VbMqzNfYgHj";
var key = Encoding.ASCII.GetBytes(jwtKey);

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.RequireHttpsMetadata = false;
    options.SaveToken = true;
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(key),
        ValidateIssuer = false,
        ValidateAudience = false
    };
});

builder.Services.AddAuthorization();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddHttpClient();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo { Title = "SendDoc API", Version = "v1" });
    // Define esquema de seguranÃ§a Bearer (JWT) para aparecer o botÃ£o Authorize
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "AutenticaÃ§Ã£o JWT. Exemplo: Bearer {seu_token}",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT"
    });
    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
});
// ServiÃ§os prÃ³prios
// Usa Azure File Share (NOTIFICACAO) para baixar os .json; se quiser voltar para Blob, troque a implementaÃ§Ã£o
builder.Services.AddSingleton<IAzureBlobService, AzureFileShareService>();
builder.Services.AddSingleton<ICertificateService, CertificateService>();
builder.Services.AddSingleton<ICertificateComunicadoNovoService, CertificateComunicadoNovoService>();
builder.Services.AddScoped<ITwilioWhatsAppService, TwilioWhatsAppService>();
builder.Services.AddScoped<IEvolutionWhatsAppService, EvolutionWhatsAppService>();

var app = builder.Build();
var swaggerEnabled = builder.Configuration.GetValue<bool>("Swagger:Enabled");

if (app.Environment.IsDevelopment() || swaggerEnabled)
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseDefaultFiles(); // Busca index.html automaticamente
app.UseStaticFiles();  // Serve arquivos da wwwroot

app.UseWhen(
    ctx => !ctx.Request.Path.StartsWithSegments("/api/evolution/whatsapp/webhook"),
    branch => branch.UseHttpsRedirection());
app.UseCors("AllowFrontend");
app.UseAuthentication();
app.UseAuthorization();

// (movido para o fim para evitar conflito com rotas /api)


// Debug: verifica ambiente de geraÃ§Ã£o de PDF HTML
app.MapGet("/api/certificado/env", (IConfiguration cfg, IWebHostEnvironment env) =>
{
    var webRoot = env.WebRootPath ?? System.IO.Path.Combine(env.ContentRootPath, "wwwroot");
    var nativePath = cfg.GetSection("Certificado:DinkToPdf:NativePath").Value ?? string.Empty;
    if (string.IsNullOrWhiteSpace(nativePath))
    {
        nativePath = System.IO.Path.Combine(webRoot, "tools", "wkhtmltox", System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows) ? "win64" : "linux-x64");
    }
    else
    {
        // Resolve relativo -> absoluto
        var norm = nativePath.Replace('/', System.IO.Path.DirectorySeparatorChar);
        if (!System.IO.Path.IsPathRooted(norm))
            nativePath = System.IO.Path.Combine(env.ContentRootPath, norm);
        else
            nativePath = norm;
    }
    var libName = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows) ? "libwkhtmltox.dll" : "libwkhtmltox.so";
    var dllPath = System.IO.Path.Combine(nativePath, libName);

    var htmlOutDir = cfg.GetSection("Certificado:HtmlOutDir").Value;
    if (string.IsNullOrWhiteSpace(htmlOutDir))
    {
        htmlOutDir = System.IO.Path.Combine(webRoot, "resources", "cert");
    }
    var files = System.IO.Directory.Exists(htmlOutDir) ? System.IO.Directory.GetFiles(htmlOutDir) : System.Array.Empty<string>();
    return Results.Ok(new
    {
        Is64Bit = System.Environment.Is64BitProcess,
        WebRoot = webRoot,
        NativePath = nativePath,
        DllExists = System.IO.File.Exists(dllPath),
        DllPath = dllPath,
        HtmlOutDir = htmlOutDir,
        OutFiles = files.Select(System.IO.Path.GetFileName).ToArray()
    });
});

// Debug: converte HTML postado em PDF e devolve para download
app.MapPost("/api/certificado/html2pdf-test", async (HttpContext ctx, ICertificateService certSvc, CancellationToken ct) =>
{
    using var sr = new StreamReader(ctx.Request.Body);
    var html = await sr.ReadToEndAsync();
    if (string.IsNullOrWhiteSpace(html)) return Results.BadRequest("HTML vazio");
    var path = await certSvc.TryGenerateHtmlPdfAsync(html, "debug_test", ct);
    if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path)) return Results.Problem("Falha ao gerar PDF do HTML");
    var bytes = await System.IO.File.ReadAllBytesAsync(path, ct);
    return Results.File(bytes, "application/pdf", "debug_test.pdf");
});

// Debug: copia artefatos do diretÃ³rio temporÃ¡rio (PS, CERT, PDF base) para wwwroot/resources/cert
app.MapPost("/api/certificado/debug/copy-temp-artifacts", (IWebHostEnvironment env) =>
{
    var webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
    var targetDir = Path.Combine(webRoot, "resources", "cert");
    Directory.CreateDirectory(targetDir);

    var tempDir = Path.Combine(Path.GetTempPath(), "senddoc-cert");
    if (!Directory.Exists(tempDir))
        return Results.Ok(new { copied = false, reason = "temp_dir_not_found", tempDir });

    static FileInfo? LatestByPattern(DirectoryInfo di, string pattern)
        => di.GetFiles(pattern, SearchOption.TopDirectoryOnly).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();

    var di = new DirectoryInfo(tempDir);
    var ps = LatestByPattern(di, "form_*.ps");
    var cert = LatestByPattern(di, "cert_*.cert");
    var pdf = LatestByPattern(di, "cert_*.pdf");

    var copied = new List<string>();
    if (ps != null)
    {
        ps.CopyTo(Path.Combine(targetDir, "last_ps.ps"), true);
        copied.Add("last_ps.ps");
    }
    if (cert != null)
    {
        cert.CopyTo(Path.Combine(targetDir, "last_cert.txt"), true);
        copied.Add("last_cert.txt");
    }
    if (pdf != null)
    {
        pdf.CopyTo(Path.Combine(targetDir, "last_ps.pdf"), true);
        copied.Add("last_ps.pdf");
    }
    return Results.Ok(new
    {
        tempDir,
        copied,
        status = copied.Count > 0 ? "ok" : "no_files"
    });
});

// Debug: mescla last_ps.pdf com last_html.pdf substituindo a pÃ¡gina 4 e retorna o PDF final
app.MapPost("/api/certificado/debug/merge-resources", async (IWebHostEnvironment env, CancellationToken ct) =>
{
    var webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
    var dir = Path.Combine(webRoot, "resources", "cert");
    var basePdfPath = Path.Combine(dir, "last_ps.pdf");
    var htmlPdfPath = Path.Combine(dir, "last_html.pdf");
    if (!System.IO.File.Exists(basePdfPath) || !System.IO.File.Exists(htmlPdfPath))
        return Results.BadRequest(new { message = "Arquivos last_ps.pdf e/ou last_html.pdf nÃ£o encontrados em resources/cert" });

    try
    {
        var finalPath = Path.Combine(dir, "last_final_after_merge.pdf");
        using (var baseDoc = new iText.Kernel.Pdf.PdfDocument(new iText.Kernel.Pdf.PdfReader(basePdfPath)))
        using (var extDoc  = new iText.Kernel.Pdf.PdfDocument(new iText.Kernel.Pdf.PdfReader(htmlPdfPath)))
        using (var outDoc  = new iText.Kernel.Pdf.PdfDocument(new iText.Kernel.Pdf.PdfWriter(finalPath)))
        {
            int n = baseDoc.GetNumberOfPages();
            if (n >= 1) baseDoc.CopyPagesTo(1, Math.Min(3, n), outDoc);
            if (extDoc.GetNumberOfPages() >= 1) extDoc.CopyPagesTo(1, 1, outDoc); else outDoc.AddNewPage();
            if (n >= 5) baseDoc.CopyPagesTo(5, n, outDoc);
        }

        var bytes = await System.IO.File.ReadAllBytesAsync(finalPath, ct);
        return Results.File(bytes, "application/pdf", "final_merged.pdf");
    }
    catch (Exception ex)
    {
        return Results.Problem($"Falha ao mesclar: {ex.Message}");
    }
});




app.MapGet("/weatherforecast", () =>
{
    var summaries = new[]
    {
        "Freezing", "Bracing", "Chilly", "Cool", "Mild", "Warm", "Balmy", "Hot", "Sweltering", "Scorching"
    };

    var forecast = Enumerable.Range(1, 5).Select(index =>
        new WeatherForecast
        (
            DateOnly.FromDateTime(DateTime.Now.AddDays(index)),
            Random.Shared.Next(-20, 55),
            summaries[Random.Shared.Next(summaries.Length)]
        ))
        .ToArray();

    return forecast;
})
.RequireAuthorization()
.WithName("GetWeatherForecast")
.WithOpenApi();

app.MapPost("/api/login", async (LoginRequest login, IConfiguration config) =>
{
    var connectionString = config.GetConnectionString("DefaultConnection");

    using var connection = new SqlConnection(connectionString);

    var usuario = await connection.QueryFirstOrDefaultAsync<dynamic>(
        @"SELECT Senha_Id, Senha_email, LTRIM(RTRIM(Senha_Senha)) AS Senha_Senha,
                 Senha_Nivel, Cliente_Id
          FROM Senha 
          WHERE Senha_email = @Login AND Senha_Status = 1",
        new { Login = login.User });

    var senhaDb = usuario?.Senha_Senha;

    if (usuario?.Senha_Senha is string senha && senha.Trim() == login.Password)
    {
        var tokenHandler = new JwtSecurityTokenHandler();
        // Define role e empresaId com base na tabela Senha
        var nivel = (int?)usuario?.Senha_Nivel ?? 1;
        var role = nivel == 0 ? "admin" : "operadora";
        int? empresaId = (int?)usuario?.Cliente_Id;

        var claims = new List<Claim>
        {
            new Claim(ClaimTypes.Name, login.User),
            new Claim(ClaimTypes.Role, role)
        };
        if (empresaId.HasValue) claims.Add(new Claim("empresaId", empresaId.Value.ToString()));

        var tokenDescriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature)
        };

        var token = tokenHandler.CreateToken(tokenDescriptor);
        var jwtToken = tokenHandler.WriteToken(token);

        return Results.Ok(new { token = jwtToken });
    }

    return Results.Unauthorized();
});

// Helper para claims
static int? GetEmpresaIdClaim(ClaimsPrincipal user)
{
    var v = user?.FindFirst("empresaId")?.Value;
    return int.TryParse(v, out var id) ? id : (int?)null;
}

app.MapPost("/esqueci-senha", async (HttpRequest req) =>
{
    var body = await new StreamReader(req.Body).ReadToEndAsync();
    var data = JsonSerializer.Deserialize<EsqueciSenhaRequest>(body);

    if (data != null && !string.IsNullOrWhiteSpace(data.Email))
    {
        Console.WriteLine($"Enviar email de recuperaÃ§Ã£o para {data.Email}");
        return Results.Ok();
    }

    return Results.BadRequest("Email invÃ¡lido.");
});

app.MapPost("/forgot-password", async (ForgotPasswordRequest? request) =>
{
    if (request?.Email is null || string.IsNullOrWhiteSpace(request.Email))
    {
        return Results.BadRequest("Email invÃ¡lido.");
    }

    var client = new SendGridClient("Bearer SUA_CHAVE_SENDGRID");
    var from = new EmailAddress("rogeriorochaneves@gmail.com", "SendDoc");
    var to = new EmailAddress(request.Email);
    var subject = "RedefiniÃ§Ã£o de senha - SendDoc";
    var plainTextContent = $"OlÃ¡, clique no link abaixo para redefinir sua senha:\nhttps://seusite.com/reset-password?email={request.Email}";
    var htmlContent = $"<strong>OlÃ¡,</strong><br>Clique <a href='https://seusite.com/reset-password?email={request.Email}'>aqui</a> para redefinir sua senha.";
    var msg = MailHelper.CreateSingleEmail(from, to, subject, plainTextContent, htmlContent);
    var response = await client.SendEmailAsync(msg);

    return Results.Ok(new { message = "Email de recuperaÃ§Ã£o enviado!" });
});

// GeraÃ§Ã£o de certificado de entrega
// Regras: sÃ³ permite se StatusEnvio for entregue(12), abriu(14) ou clicou(13).
// ParÃ¢metros aceitos:
// - xIdMessage: string identificador do envio (valida status no banco)
// - notif: cÃ³digo da notificaÃ§Ã£o (ex.: 7779999) ou nome completo (ex.: N7779999.json)
// Retorna application/pdf
app.MapPost("/api/notificacoes/{xIdMessage}/certificado", async (
    string xIdMessage,
    HttpContext ctx,
    IConfiguration cfg,
    IAzureBlobService blobSvc,
    ICertificateService certSvc,
    string? codigo,
    CancellationToken ct) =>
{
    // 1) Valida status pelo X_Id_Message
    await using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    var row = await cn.QueryFirstOrDefaultAsync(@"SELECT TOP 1 StatusEnvio, 
                                                         ea.Arquivo_Nome,
                                                         ec.codigo
                                                  FROM Emails e
                                                  JOIN Email_Arquivo ea ON e.Arquivo_id = ea.Arquivo_Id
                                                  JOIN Email_Cliente ec ON e.Email_Cliente_Id = ec.Id
                                                  WHERE e.X_Id_Message = @x",
        new { x = xIdMessage });
    if (row is null && !string.IsNullOrWhiteSpace(codigo))
    {
        // Fallback: busca pelo cÃ³digo do cliente (registro mais recente)
        row = await cn.QueryFirstOrDefaultAsync(@"SELECT TOP 1 StatusEnvio,
                                                         ea.Arquivo_Nome,
                                                         ec.codigo
                                                  FROM Emails e
                                                  JOIN Email_Arquivo ea ON e.Arquivo_id = ea.Arquivo_Id
                                                  JOIN Email_Cliente ec ON e.Email_Cliente_Id = ec.Id
                                                  WHERE ec.codigo = @codigo
                                                  ORDER BY e.dtEnvio DESC",
            new { codigo });
    }
    if (row is null) return Results.NotFound(new { message = "Envio nÃ£o encontrado." });

    int status = 0; try { status = (int)row.StatusEnvio; } catch { }
    if (!(status == 12 || status == 13 || status == 14))
        return Results.BadRequest(new { message = "Certificado disponÃ­vel apenas para entregue, aberto ou clicado." });

    // 2) Descobre nome do JSON: pasta do arquivo original, Legacy, e por fim NOTIFICACAO.
    string codigoVal = SafeString(row.codigo);
    Stream? stream = null;
    foreach (var name in BuildNotificationJsonCandidates(codigoVal, SafeString(row.Arquivo_Nome)))
    {
        stream = await blobSvc.TryDownloadAsync(name, ct);
        if (stream != null) break;
    }
    if (stream is null) return Results.NotFound(new { message = "Arquivo JSON da notificaÃ§Ã£o nÃ£o encontrado no storage." });

    // 4) Gera PDF
    var pdf = await certSvc.TryGenerateAsync(stream, ct);
    if (pdf is null) return Results.Problem("Falha ao gerar PDF do certificado.", statusCode: 500);

    var fileName = $"certificado_{codigoVal}_{DateTime.UtcNow:yyyyMMddHHmmss}.pdf";
    ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{fileName}\"";
    return Results.File(pdf, "application/pdf", fileName);

    static string SafeString(object? o) => (o?.ToString() ?? string.Empty).Trim();
}).RequireAuthorization();

// Verifica disponibilidade para gerar certificado (status + existÃªncia do JSON no Blob)
app.MapGet("/api/notificacoes/{xIdMessage}/certificado/available", async (
    string xIdMessage,
    IConfiguration cfg,
    IAzureBlobService blobSvc,
    string? codigo,
    CancellationToken ct) =>
{
    await using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    var row = await cn.QueryFirstOrDefaultAsync(@"SELECT TOP 1 StatusEnvio, ea.Arquivo_Nome, ec.codigo
                                                  FROM Emails e
                                                  JOIN Email_Arquivo ea ON e.Arquivo_id = ea.Arquivo_Id
                                                  JOIN Email_Cliente ec ON e.Email_Cliente_Id = ec.Id
                                                  WHERE e.X_Id_Message = @x",
        new { x = xIdMessage });
    if (row is null && !string.IsNullOrWhiteSpace(codigo))
    {
        row = await cn.QueryFirstOrDefaultAsync(@"SELECT TOP 1 StatusEnvio, ea.Arquivo_Nome, ec.codigo
                                                  FROM Emails e
                                                  JOIN Email_Arquivo ea ON e.Arquivo_id = ea.Arquivo_Id
                                                  JOIN Email_Cliente ec ON e.Email_Cliente_Id = ec.Id
                                                  WHERE ec.codigo = @codigo
                                                  ORDER BY e.dtEnvio DESC",
            new { codigo });
    }
    if (row is null) return Results.Ok(new { available = false, reason = "envio_nao_encontrado" });
    int status = 0; try { status = (int)row.StatusEnvio; } catch { }
    if (!(status == 12 || status == 13 || status == 14))
        return Results.Ok(new { available = false, reason = "status_invalido" });

    string codigoVal = (row.codigo?.ToString() ?? string.Empty).Trim();
    Stream? s = null;
    foreach (var n in BuildNotificationJsonCandidates(codigoVal, (row.Arquivo_Nome?.ToString() ?? string.Empty).Trim()))
    {
        s = await blobSvc.TryDownloadAsync(n, ct);
        if (s != null) break;
    }
    bool ok = s != null;
    return Results.Ok(new { available = ok });
}).RequireAuthorization();

// Disponibilidade por nÃºmero de notificaÃ§Ã£o (ex.: notif=7779999)
app.MapGet("/api/notificacoes/certificado/available", async (
    string notif,
    IConfiguration cfg,
    IAzureBlobService blobSvc,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(notif)) return Results.BadRequest(new { available = false, reason = "notif_invalido" });
    var arquivoOriginal = await TryGetNotificationOriginalFileNameAsync(cfg, notif, ct);
    var candidates = BuildNotificationJsonCandidates(notif, arquivoOriginal);
    System.IO.Stream? s = null;
    foreach (var n in candidates)
    {
        s = await blobSvc.TryDownloadAsync(n, ct);
        if (s != null) break;
    }
    if (s is null) return Results.Ok(new { available = false, reason = "json_nao_encontrado" });

    using var doc = await System.Text.Json.JsonDocument.ParseAsync(s, cancellationToken: ct);
    bool ok = HasAllowedEvent(doc);
    return Results.Ok(new { available = ok, reason = ok ? null : "status_invalido" });

    static bool HasAllowedEvent(System.Text.Json.JsonDocument json)
    {
        if (!json.RootElement.TryGetProperty("eventos", out var arr) || arr.ValueKind != System.Text.Json.JsonValueKind.Array)
            return false;
        foreach (var e in arr.EnumerateArray())
        {
            var ev = e.TryGetProperty("event", out var v) ? v.GetString()?.ToLowerInvariant() : null;
            if (ev == "delivered" || ev == "open" || ev == "click") return true;
        }
        return false;
    }
}).RequireAuthorization();

// GeraÃ§Ã£o por nÃºmero de notificaÃ§Ã£o (ex.: notif=7779999)
app.MapPost("/api/notificacoes/certificado", async (
    string notif,
    HttpContext ctx,
    IConfiguration cfg,
    IAzureBlobService blobSvc,
    ICertificateService certSvc,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(notif)) return Results.BadRequest(new { message = "notif_invalido" });
    var arquivoOriginal = await TryGetNotificationOriginalFileNameAsync(cfg, notif, ct);
    var candidates = BuildNotificationJsonCandidates(notif, arquivoOriginal);
    System.IO.Stream? s = null;
    foreach (var n in candidates)
    {
        s = await blobSvc.TryDownloadAsync(n, ct);
        if (s != null) break;
    }
    if (s is null) return Results.NotFound(new { message = "Arquivo JSON nÃ£o encontrado no storage." });

    // Valida eventos permitidos no prÃ³prio JSON
    using (var tmpDoc = await System.Text.Json.JsonDocument.ParseAsync(s, cancellationToken: ct))
    {
        bool ok = false;
        if (tmpDoc.RootElement.TryGetProperty("eventos", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray())
            {
                var ev = e.TryGetProperty("event", out var v) ? v.GetString()?.ToLowerInvariant() : null;
                if (ev == "delivered" || ev == "open" || ev == "click") { ok = true; break; }
            }
        }
        if (!ok) return Results.BadRequest(new { message = "Certificado disponÃ­vel apenas para entregue, aberto ou clicado." });
    }

    // Reabra o stream para geraÃ§Ã£o
    foreach (var n in candidates)
    {
        s = await blobSvc.TryDownloadAsync(n, ct);
        if (s != null) break;
    }
    var pdf = await certSvc.TryGenerateAsync(s!, ct);
    if (pdf is null) return Results.Problem("Falha ao gerar PDF do certificado.", statusCode: 500);

    var fileName = $"certificado_{notif}_{DateTime.UtcNow:yyyyMMddHHmmss}.pdf";
    ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{fileName}\"";
    return Results.File(pdf, "application/pdf", fileName);
}).RequireAuthorization();

app.MapPost("/api/notificacoes/certificado/email", async (
    NotificacaoCertificadoEmailRequest? request,
    HttpContext ctx,
    IConfiguration cfg,
    IAzureBlobService blobSvc,
    ICertificateService certSvc,
    CancellationToken ct) =>
{
    if (!HasValidFixedHash(ctx.Request, cfg))
        return Results.Unauthorized();

    if (request is null || string.IsNullOrWhiteSpace(request.Notif))
        return Results.BadRequest(new { message = "notif_invalido" });

    if (string.IsNullOrWhiteSpace(request.Email))
        return Results.BadRequest(new { message = "email_invalido" });

    try
    {
        _ = new System.Net.Mail.MailAddress(request.Email.Trim());
    }
    catch
    {
        return Results.BadRequest(new { message = "email_invalido" });
    }

    var arquivoOriginal = await TryGetNotificationOriginalFileNameAsync(cfg, request.Notif, ct);
    var jsonBytes = await TryLoadNotificationJsonAsync(blobSvc, request.Notif, arquivoOriginal, ct);
    if (jsonBytes is null)
        return Results.NotFound(new { message = "Arquivo JSON não encontrado no storage." });

    using (var tmpDoc = System.Text.Json.JsonDocument.Parse(jsonBytes))
    {
        if (!HasAllowedNotificationEvent(tmpDoc))
            return Results.BadRequest(new { message = "Certificado disponível apenas para entregue, aberto ou clicado." });
    }

    await using var jsonStream = new MemoryStream(jsonBytes);
    var pdf = await certSvc.TryGenerateAsync(jsonStream, ct);
    if (pdf is null)
        return Results.Problem("Falha ao gerar PDF do certificado.", statusCode: 500);

    var sendGridApiKey = cfg["SendGrid:ApiKey"];
    var fromEmail = cfg["SendGrid:CertificateFromEmail"] ?? cfg["SendGrid:FromEmail"];
    var fromName = cfg["SendGrid:CertificateFromName"] ?? cfg["SendGrid:FromName"] ?? "SendDoc";
    if (string.IsNullOrWhiteSpace(sendGridApiKey) || string.IsNullOrWhiteSpace(fromEmail))
        return Results.Problem("Configuração de email não encontrada.", statusCode: 500);

    var notifNormalizada = request.Notif.Trim();
    var fileName = $"certificado_{notifNormalizada}_{DateTime.UtcNow:yyyyMMddHHmmss}.pdf";
    var subject = string.IsNullOrWhiteSpace(request.Subject)
        ? $"Certificado da notificação {notifNormalizada}"
        : request.Subject.Trim();
    var plainTextContent = string.IsNullOrWhiteSpace(request.Body)
        ? $"Segue em anexo o certificado da notificação {notifNormalizada}."
        : request.Body.Trim();
    var htmlContent = System.Net.WebUtility.HtmlEncode(plainTextContent).Replace("\n", "<br>");

    var client = new SendGridClient(sendGridApiKey);
    var from = new EmailAddress(fromEmail, fromName);
    var to = new EmailAddress(request.Email.Trim());
    var msg = MailHelper.CreateSingleEmail(from, to, subject, plainTextContent, htmlContent);
    msg.AddAttachment(fileName, Convert.ToBase64String(pdf), "application/pdf");

    var response = await client.SendEmailAsync(msg, ct);
    if (!response.IsSuccessStatusCode)
    {
        var errorBody = await response.Body.ReadAsStringAsync(ct);
        return Results.Problem(
            detail: string.IsNullOrWhiteSpace(errorBody) ? "Falha ao enviar email." : errorBody,
            statusCode: (int)response.StatusCode);
    }

    return Results.Ok(new
    {
        message = "Email enviado com sucesso.",
        notif = notifNormalizada,
        email = request.Email.Trim(),
        fileName
    });
});

app.MapGet("/ultimos-arquivos", async (IConfiguration config) =>
{
    var connectionString = config.GetConnectionString("DefaultConnection");

    using var connection = new SqlConnection(connectionString);
    var arquivos = await connection.QueryAsync(@"
       SELECT TOP (10) [Arquivo_Id]
      ,[Arquivo_Nome]
      ,[Arquivo_Quant]  
  FROM [dbo].[Email_Arquivo]
  order by Arquivo_Id desc");

    return Results.Ok(arquivos);
});

app.MapGet("/grafico-7dias", async (HttpContext context) =>
{
    var config = context.RequestServices.GetService<IConfiguration>();
    var connectionString = config.GetConnectionString("DefaultConnection");

    using var connection = new SqlConnection(connectionString);

    var sql = @"
        SELECT DATENAME(WEEKDAY, dtEnvio) AS DiaSemana,
               SUM(ISNULL(QuantEnvio, 1)) AS TotalEnvios
        FROM Emails
        WHERE dtEnvio >= DATEADD(DAY, -6, CAST(GETDATE() AS DATE))
        GROUP BY DATENAME(WEEKDAY, dtEnvio), DATEPART(WEEKDAY, dtEnvio)
        ORDER BY DATEPART(WEEKDAY, dtEnvio);";

    var dados = await connection.QueryAsync(sql);
    return Results.Ok(dados);
});

app.MapGet("/grafico-30dias", async (HttpContext context) =>
{
    var config = context.RequestServices.GetService<IConfiguration>();
    var connectionString = config.GetConnectionString("DefaultConnection");

    using var connection = new SqlConnection(connectionString);

    var sql = @"
    SELECT 
    FORMAT(DATEADD(DAY, 1 - DATEPART(WEEKDAY, dtEnvio), CAST(dtEnvio AS DATE)), 'dd/MM') 
        + ' - ' + 
    FORMAT(DATEADD(DAY, 7 - DATEPART(WEEKDAY, dtEnvio), CAST(dtEnvio AS DATE)), 'dd/MM') 
        AS Semana,
    SUM(ISNULL(QuantEnvio, 1)) AS TotalEnvios,
    MIN(CAST(dtEnvio AS DATE)) AS DataOrdenacao
FROM Emails
WHERE dtEnvio >= DATEADD(DAY, -29, CAST(GETDATE() AS DATE))
GROUP BY 
    DATEADD(DAY, 1 - DATEPART(WEEKDAY, dtEnvio), CAST(dtEnvio AS DATE))
ORDER BY DataOrdenacao ASC;";

    var dados = await connection.QueryAsync(sql);
    return Results.Ok(dados);
});

// Novos endpoints dos grÃ¡ficos 7 e 30 dias
app.MapGet("/api/emails/resumo7dias", async (HttpContext ctx, IConfiguration config) =>
{
    var connStr = config.GetConnectionString("DefaultConnection");
    using var conn = new SqlConnection(connStr);

    var sql = @"
        SELECT 
            dia_mes, 
            entregues, 
            cliques, 
            abertos, 
            falhas
        FROM Email_ResumoEnvio7Dias
        ORDER BY dia_mes";

    // Nota: se sua visÃ£o tiver coluna de cliente/empresa, aplique filtro aqui com base em GetEmpresaIdClaim
    var isAdmin = ctx.User?.IsInRole("admin") == true;
    var empresaId = GetEmpresaIdClaim(ctx.User);
    if (!isAdmin && empresaId.HasValue)
    {
        sql = sql.Replace("FROM Email_ResumoEnvio7Dias", "FROM Email_ResumoEnvio7Dias WHERE Cliente_Id = @empresaId");
    }

    var result = await conn.QueryAsync(sql, new { empresaId });
    return Results.Ok(result);
}).RequireAuthorization();

app.MapGet("/api/emails/resumo30dias", async (HttpContext ctx, IConfiguration config) =>
{
    var connStr = config.GetConnectionString("DefaultConnection");
    using var conn = new SqlConnection(connStr);

    var sql = @"
        SELECT 
            dia_mes, 
            entregues, 
            cliques, 
            abertos, 
            falhas
        FROM Email_ResumoEnvio30Dias";

    var isAdmin = ctx.User?.IsInRole("admin") == true;
    var empresaId = GetEmpresaIdClaim(ctx.User);
    if (!isAdmin && empresaId.HasValue)
    {
        sql += " WHERE Cliente_Id = @empresaId";
    }

    var result = await conn.QueryAsync(sql, new { empresaId });
    return Results.Ok(result);
}).RequireAuthorization();

app.MapGet("/api/emails/metricas", async (IConfiguration config) =>
{
    var connStr = config.GetConnectionString("DefaultConnection");
    using var conn = new SqlConnection(connStr);

    var result = await conn.QueryFirstAsync(@"
        SELECT
            COUNT(*) AS TotalEmails,
            SUM(CASE WHEN StatusEnvio = 12 THEN 1 ELSE 0 END) AS Entregues,
            SUM(CASE WHEN StatusEnvio = 14 THEN 1 ELSE 0 END) AS Abertos,
            SUM(CASE WHEN StatusEnvio BETWEEN 21 AND 29 THEN 1 ELSE 0 END) AS Falhas
        FROM Emails
        WHERE dtEnvio >= DATEADD(DAY, -30, CAST(GETDATE() AS DATE))");

    return Results.Ok(result);
}).RequireAuthorization();

// Program.cs
app.MapGet("/api/emails/ultimos-arquivos", async (HttpContext ctx, IConfiguration config) =>
{
    var q = (ctx.Request.Query["q"].ToString() ?? "").Trim();        // nome do arquivo OU sÃ³ a remessa (dÃ­gitos no nome)
    var page = int.TryParse(ctx.Request.Query["page"], out var p) && p > 0 ? p : 1;
    var pageSize = int.TryParse(ctx.Request.Query["pageSize"], out var ps) && ps > 0 ? Math.Min(ps, 100) : 10;
    var offset = (page - 1) * pageSize;

    using var conn = new SqlConnection(config.GetConnectionString("DefaultConnection"));

    // filtro: por nome (LIKE) OU por remessa (qualquer sequÃªncia de dÃ­gitos no nome do arquivo)
    // Ex.: "I.FECOP.BE.4582274.43937.TXT" â†’ remessa 4582274
    var where = @"
        1=1
        AND (
              @q = N''
           OR  ea.Arquivo_Nome LIKE N'%' + @q + N'%'
           OR ( @qDigits <> N'' AND ea.Arquivo_Nome LIKE N'%' + @qDigits + N'%' )
        )";

    var sqlCount = $@"
        SELECT COUNT(DISTINCT ea.Arquivo_Id)
        FROM Email_Arquivo ea WITH (NOLOCK)
        LEFT JOIN Emails e WITH (NOLOCK) ON e.Arquivo_id = ea.Arquivo_Id
        WHERE {where};";

    var sqlPage = $@"
        ;WITH agg AS (
            SELECT 
                ea.Arquivo_Id,
                ea.Arquivo_Nome AS NomeArquivo,
                MAX(e.dtVencimento) AS Vencimento,
                ea.Arquivo_Quant AS Quantidade,
                COUNT(e.X_Id_Message) AS Enviados,
                CAST(CASE WHEN ea.Arquivo_Quant = 0 THEN 0
                          ELSE (COUNT(e.X_Id_Message) * 100.0) / ea.Arquivo_Quant END AS DECIMAL(5,2)) AS StatusEnvio
            FROM Email_Arquivo ea WITH (NOLOCK)
            LEFT JOIN Emails e WITH (NOLOCK) ON e.Arquivo_id = ea.Arquivo_Id
            WHERE {where}
            GROUP BY ea.Arquivo_Id, ea.Arquivo_Nome, ea.Arquivo_Quant
        )
        SELECT *
        FROM agg
        ORDER BY Arquivo_Id DESC
        OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY;";

    // extrai apenas dÃ­gitos de q (se for remessa)
    string qDigits = new string(q.Where(char.IsDigit).ToArray());

    var total = await conn.ExecuteScalarAsync<int>(sqlCount, new { q, qDigits });
    var items = (await conn.QueryAsync(sqlPage, new { q, qDigits, offset, pageSize })).ToList();

    return Results.Ok(new
    {
        page,
        pageSize,
        total,
        items
    });
}).RequireAuthorization();


app.MapGet("/api/emails/resumo-geral", async (IConfiguration config) =>
{
    var connStr = config.GetConnectionString("DefaultConnection");
    using var conn = new SqlConnection(connStr);

    var result = await conn.QueryFirstOrDefaultAsync(@"
        SELECT 
            COUNT(*) AS totalEnviados,
            SUM(CASE WHEN StatusEnvio = 12 THEN 1 ELSE 0 END) AS entregues,
            SUM(CASE WHEN StatusEnvio BETWEEN 21 AND 29 THEN 1 ELSE 0 END) AS falhas,
            ROUND(
                100.0 * SUM(CASE WHEN StatusEnvio = 12 THEN 1 ELSE 0 END) / NULLIF(COUNT(*), 0), 1
            ) AS taxaEntrega,
            ROUND(
                100.0 * SUM(CASE WHEN StatusEnvio = 14 THEN 1 ELSE 0 END) / NULLIF(COUNT(*), 0), 1
            ) AS taxaAbertura
        FROM Emails
        WHERE dtEnvio >= DATEADD(DAY, -30, GETDATE());
    ");

    return Results.Ok(result);
}).RequireAuthorization();

app.MapGet("/api/emails/resumo-envio", async (HttpContext context, IConfiguration config) =>
{
    var daysParam = context.Request.Query["dias"].ToString();
    int dias = string.IsNullOrEmpty(daysParam) ? 7 : int.Parse(daysParam);

    var connStr = config.GetConnectionString("DefaultConnection");
    using var conn = new SqlConnection(connStr);

    var sql = @"
        SELECT
            COUNT(*) AS Total,
            SUM(CASE WHEN StatusEnvio = 12 THEN 1 ELSE 0 END) AS Entregues,
            SUM(CASE WHEN StatusEnvio = 14 THEN 1 ELSE 0 END) AS Abertos,
            SUM(CASE WHEN StatusEnvio = 13 THEN 1 ELSE 0 END) AS Cliques
        FROM Emails
        WHERE dtEnvio >= DATEADD(DAY, -@dias, CAST(GETDATE() AS DATE));
    ";

    var result = await conn.QueryFirstAsync(sql, new { dias });

    return Results.Ok(result);
});

app.MapGet("/api/relatorios", async (HttpContext context, IConfiguration config) =>
{
    var search = context.Request.Query["q"].ToString()?.Trim();
    if (string.IsNullOrEmpty(search))
        return Results.BadRequest("Informe ao menos 2 caracteres.");

    var connStr = config.GetConnectionString("DefaultConnection");
    using var conn = new SqlConnection(connStr);

    string sql;
    object param;

    // caso 1: busca numÃ©rica pura
    if (long.TryParse(search, out var num))
    {
        sql = @"
            SELECT TOP (200)
                e.X_Id_Message, e.dtEnvio, e.dtVencimento, e.StatusEnvio,
                ea.Arquivo_Nome, ec.codigo, ec.email, ec.nome, c.Cliente_NickName
            FROM Emails e
            JOIN Email_Cliente ec ON e.Email_Cliente_Id = ec.Id
            JOIN Email_Arquivo ea ON e.Arquivo_id = ea.Arquivo_Id
            JOIN Cliente c ON ec.cliente_id = c.Cliente_Id
            WHERE e.XId_Num = @num
            ORDER BY e.dtEnvio DESC";
        param = new { num };
    }
    // caso 2: comeÃ§a com N ou C (obrigaÃ§Ã£o/comunicado)
    else if (search.Length > 1 && (search[0] == 'N' || search[0] == 'C') &&
             long.TryParse(search.Substring(1), out var suf))
    {
        var prefix = search.Substring(0, 1);
        sql = @"
            SELECT TOP (200)
                e.X_Id_Message, e.dtEnvio, e.dtVencimento, e.StatusEnvio,
                ea.Arquivo_Nome, ec.codigo, ec.email, ec.nome, c.Cliente_NickName
            FROM Emails e
            JOIN Email_Cliente ec ON e.Email_Cliente_Id = ec.Id
            JOIN Email_Arquivo ea ON e.Arquivo_id = ea.Arquivo_Id
            JOIN Cliente c ON ec.cliente_id = c.Cliente_Id
            WHERE e.XId_Prefix = @prefix AND e.XId_Num = @suf
            ORDER BY e.dtEnvio DESC";
        param = new { prefix, suf };
    }
    // caso 3: e-mail exato
    else if (search.Contains("@"))
    {
        sql = @"
            SELECT TOP (200)
                e.X_Id_Message, e.dtEnvio, e.dtVencimento, e.StatusEnvio,
                ea.Arquivo_Nome, ec.codigo, ec.email, ec.nome, c.Cliente_NickName
            FROM Emails e
            JOIN Email_Cliente ec ON e.Email_Cliente_Id = ec.Id
            JOIN Email_Arquivo ea ON e.Arquivo_id = ea.Arquivo_Id
            JOIN Cliente c ON ec.cliente_id = c.Cliente_Id
            WHERE ec.email = @search
            ORDER BY e.dtEnvio DESC";
        param = new { search };
    }
    // caso 4: cÃ³digo exato
    else
    {
        sql = @"
            SELECT TOP (200)
                e.X_Id_Message, e.dtEnvio, e.dtVencimento, e.StatusEnvio,
                ea.Arquivo_Nome, ec.codigo, ec.email, ec.nome, c.Cliente_NickName
            FROM Emails e
            JOIN Email_Cliente ec ON e.Email_Cliente_Id = ec.Id
            JOIN Email_Arquivo ea ON e.Arquivo_id = ea.Arquivo_Id
            JOIN Cliente c ON ec.cliente_id = c.Cliente_Id
            WHERE ec.codigo = @search
            ORDER BY e.dtEnvio DESC";
        param = new { search };
    }

    var result = await conn.QueryAsync(sql, param, commandTimeout: 60);
    return Results.Ok(result);
});

app.MapGet("/api/emails/busca", async (string q, IConfiguration config, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(q) || q.Trim().Length < 2)
        return Results.BadRequest("Informe ao menos 2 caracteres.");

    var connStr = config.GetConnectionString("DefaultConnection");

    try
    {
        using var conn = new SqlConnection(connStr);
        await conn.OpenAsync(ct);

        // aumenta o timeout (padrÃ£o Ã© 30s â†’ aqui vai p/ 120s)
        var rows = await conn.QueryAsync(
            sql: "dbo.BuscaEnvios",
            param: new { q = q.Trim() },
            commandType: CommandType.StoredProcedure,
            commandTimeout: 120);

        return Results.Ok(rows);
    }
    catch (SqlException ex)
    {
        Console.Error.WriteLine($"[SQL] {ex.Message}");
        return Results.Problem("Erro ao consultar os dados.", statusCode: 500);
    }
})
// .RequireAuthorization() 
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest)
.Produces(StatusCodes.Status500InternalServerError)
.WithName("BuscarEnvios");


// /api/monitor/empresa-produto?from=2025-08-01&to=2025-08-22&empresaId=123
app.MapGet("/api/monitor/empresa-produto", async (
    HttpContext ctx, DateTime from, DateTime to, int? empresaId, IConfiguration cfg) =>
{
    using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    var claimed = GetEmpresaIdClaim(ctx.User);
    var isAdmin = ctx.User?.IsInRole("admin") == true;
    if (!isAdmin && claimed.HasValue)
    {
        empresaId = claimed.Value; // forÃ§a filtro
    }
    var sql = @"
      SELECT Empresa_Id, Produto, Dia, Total, Entregues, Abertos, Cliques, Falhas
      FROM dbo.Email_Agg_Diario_EmpresaProduto
      WHERE Dia BETWEEN @from AND @to
        AND (@empresaId IS NULL OR Empresa_Id = @empresaId)
      ORDER BY Empresa_Id, Produto, Dia";
    var rows = await cn.QueryAsync(sql, new { from = from.Date, to = to.Date, empresaId });
    return Results.Ok(rows);
}).RequireAuthorization();

// /api/monitor/arquivos?from=2025-07-23&to=2025-08-22
// ObservaÃ§Ã£o: estes nÃºmeros representam a janela; combine com Email_Arquivo para nome/quantidade total.
app.MapGet("/api/monitor/arquivos", async (
    HttpContext ctx, DateTime from, DateTime to, IConfiguration cfg) =>
{
    using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    var sql = @"
      SELECT a.Arquivo_Id, ea.Arquivo_Nome, ea.Arquivo_Quant,
             a.Enviados, a.Entregues, a.Abertos, a.Cliques, a.Falhas, a.UltimoVenc
      FROM dbo.Email_Agg_Arquivo a
      JOIN dbo.Email_Arquivo ea ON ea.Arquivo_Id = a.Arquivo_Id
      -- como a tabela Ã© janela (30d), ignore from/to ou valide UltimoVenc:
      WHERE a.UltimoVenc BETWEEN @from AND @to
      ORDER BY a.UltimoVenc DESC, a.Arquivo_Id DESC";
    // Opcional: restringir por operadora via EXISTS, semelhante a outros endpoints
    var isAdmin = ctx.User?.IsInRole("admin") == true;
    var empresaId = GetEmpresaIdClaim(ctx.User);
    if (!isAdmin && empresaId.HasValue)
    {
        sql = sql.Replace("ORDER BY a.UltimoVenc DESC, a.Arquivo_Id DESC",
            "AND EXISTS (SELECT 1 FROM Emails e2 JOIN Email_Cliente ec2 ON e2.Email_Cliente_Id=ec2.Id WHERE e2.Arquivo_id = a.Arquivo_Id AND ec2.cliente_id = @empresaId) ORDER BY a.UltimoVenc DESC, a.Arquivo_Id DESC");
    }
    var rows = await cn.QueryAsync(sql, new { from = from.Date, to = to.Date, empresaId });
    return Results.Ok(rows);
}).RequireAuthorization();

app.MapPost("/api/aggregates/run-incremental", async (IConfiguration cfg) =>
{
    using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    await cn.ExecuteAsync("dbo.RebuildAggregates_Incremental", commandType: CommandType.StoredProcedure);
    return Results.Ok(new { ok = true, ran = "incremental" });
});

app.MapPost("/api/aggregates/run-window30", async (IConfiguration cfg) =>
{
    using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    await cn.ExecuteAsync("dbo.RebuildAggregates_Window30", commandType: CommandType.StoredProcedure);
    return Results.Ok(new { ok = true, ran = "window30" });
});

app.MapGet("/api/aggregates/status/{runId:long}", async (long runId, IConfiguration cfg) =>
{
    using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    var row = await cn.QueryFirstOrDefaultAsync(
        "SELECT RunId, Kind, StartedAt, FinishedAt, Status, ErrorText FROM dbo.Aggregation_RunLog WHERE RunId=@runId",
        new { runId });
    return row is null ? Results.NotFound() : Results.Ok(row);
});

// Endpoints manuais (opcional, para "forÃ§ar" na mÃ£o)
app.MapPost("/api/aggregates/queue-incremental", async (IConfiguration cfg) =>
{
    var cs = cfg.GetConnectionString("DefaultConnection");
    _ = Task.Run(async () =>
    {
        try
        {
            using var cn = new SqlConnection(cs);
            await cn.OpenAsync();
            // timeout maior
            var cmd = new CommandDefinition("dbo.RebuildAggregates_Incremental",
                commandType: CommandType.StoredProcedure, commandTimeout: 1800);
            await cn.ExecuteAsync(cmd);
        }
        catch { /* logue se quiser */ }
    });
    return Results.Accepted();
});

app.MapPost("/api/aggregates/queue-window30", async (IConfiguration cfg) =>
{
    var cs = cfg.GetConnectionString("DefaultConnection");
    _ = Task.Run(async () =>
    {
        try
        {
            using var cn = new SqlConnection(cs);
            await cn.OpenAsync();
            var cmd = new CommandDefinition("dbo.RebuildAggregates_Window30",
                commandType: CommandType.StoredProcedure, commandTimeout: 3600);
            await cn.ExecuteAsync(cmd);
        }
        catch { /* logue se quiser */ }
    });
    return Results.Accepted();
});

app.MapGet("/api/relatorios/operadora", async (HttpContext ctx, IConfiguration cfg) =>
{
    var qs = ctx.Request.Query;
    var from = qs["from"].ToString();
    var to   = qs["to"].ToString();
    var empresa = qs["empresa"].ToString()?.Trim(); // nickname ou id
    var page = int.TryParse(qs["page"], out var p) ? Math.Max(1,p) : 1;
    var pageSize = int.TryParse(qs["pageSize"], out var ps) ? Math.Clamp(ps,1,200) : 10;

    using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));

    var where = @"
        WHERE e.dtEnvio >= @from AND e.dtEnvio < DATEADD(DAY, 1, @to)";
    var isAdmin = ctx.User?.IsInRole("admin") == true;
    var empresaId = GetEmpresaIdClaim(ctx.User);
    if (!isAdmin && empresaId.HasValue)
        where += " AND c.Cliente_Id = @empresaId";
    else if (!string.IsNullOrEmpty(empresa))
        where += " AND (c.Cliente_NickName = @empresa OR c.Cliente_Id = TRY_CAST(@empresa AS INT))";

    var sqlCount = $@"
        SELECT COUNT(*) 
        FROM (
            SELECT c.Cliente_NickName, CONVERT(date,e.dtVencimento) AS Dia
            FROM Emails e
            JOIN Email_Cliente ec ON e.Email_Cliente_Id = ec.Id
            JOIN Cliente c ON ec.cliente_id = c.Cliente_Id
            {where}
            GROUP BY c.Cliente_NickName, CONVERT(date,e.dtVencimento)
        ) x";

    var sql = $@"
        WITH X AS (
            SELECT 
                c.Cliente_NickName,
                CONVERT(date,e.dtVencimento) AS Dia,
                COUNT(*) AS Total,
                SUM(CASE WHEN e.StatusEnvio=12 THEN 1 ELSE 0 END) AS Entregues,
                SUM(CASE WHEN e.StatusEnvio=14 THEN 1 ELSE 0 END) AS Abertos,
                SUM(CASE WHEN e.StatusEnvio=13 THEN 1 ELSE 0 END) AS Cliques,
                SUM(CASE WHEN e.StatusEnvio BETWEEN 21 AND 29 THEN 1 ELSE 0 END) AS Falhas
            FROM Emails e
            JOIN Email_Cliente ec ON e.Email_Cliente_Id = ec.Id
            JOIN Cliente c ON ec.cliente_id = c.Cliente_Id
            {where}
            GROUP BY c.Cliente_NickName, CONVERT(date,e.dtVencimento)
        )
        SELECT * FROM X
        ORDER BY Dia DESC, Cliente_NickName
        OFFSET (@page-1)*@pageSize ROWS FETCH NEXT @pageSize ROWS ONLY;";

    var total = await conn.ExecuteScalarAsync<int>(sqlCount, new { from, to, empresa, empresaId });
    var items = await conn.QueryAsync(sql, new { from, to, empresa, page, pageSize, empresaId });

    return Results.Ok(new { items, total, page, pageSize });
}).RequireAuthorization();

app.MapGet("/api/relatorios/operadora/export", async (HttpContext ctx, IConfiguration cfg) =>
{
    var qs = ctx.Request.Query;
    var from = qs["from"].ToString();
    var to   = qs["to"].ToString();
    var empresa = qs["empresa"].ToString()?.Trim();

    using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    var where = @"
        WHERE e.dtEnvio >= @from AND e.dtEnvio < DATEADD(DAY, 1, @to)";
    var isAdmin = ctx.User?.IsInRole("admin") == true;
    var empresaId = GetEmpresaIdClaim(ctx.User);
    if (!isAdmin && empresaId.HasValue)
        where += " AND c.Cliente_Id = @empresaId";
    else if (!string.IsNullOrEmpty(empresa))
        where += " AND (c.Cliente_NickName = @empresa OR c.Cliente_Id = TRY_CAST(@empresa AS INT))";

    var sql = $@"
        SELECT 
            c.Cliente_NickName,
            CONVERT(date,e.dtVencimento) AS Dia,
            COUNT(*) AS Total,
            SUM(CASE WHEN e.StatusEnvio=12 THEN 1 ELSE 0 END) AS Entregues,
            SUM(CASE WHEN e.StatusEnvio=14 THEN 1 ELSE 0 END) AS Abertos,
            SUM(CASE WHEN e.StatusEnvio=13 THEN 1 ELSE 0 END) AS Cliques,
            SUM(CASE WHEN e.StatusEnvio BETWEEN 21 AND 29 THEN 1 ELSE 0 END) AS Falhas
        FROM Emails e
        JOIN Email_Cliente ec ON e.Email_Cliente_Id = ec.Id
        JOIN Cliente c ON ec.cliente_id = c.Cliente_Id
        {where}
        GROUP BY c.Cliente_NickName, CONVERT(date,e.dtVencimento)
        ORDER BY Dia DESC, Cliente_NickName;";

    var rows = await conn.QueryAsync(sql, new { from, to, empresa, empresaId });

    var sb = new System.Text.StringBuilder();
    sb.AppendLine("Operadora;Dia;Total;Entregues;Abertos;Cliques;Falhas");
    foreach (var r in rows)
        sb.AppendLine($"{r.Cliente_NickName};{((DateTime)r.Dia):yyyy-MM-dd};{r.Total};{r.Entregues};{r.Abertos};{r.Cliques};{r.Falhas}");

    var bytes = System.Text.Encoding.UTF8.GetBytes(sb.ToString());
    return Results.File(bytes, "text/csv; charset=utf-8", $"operadora_{DateTime.UtcNow:yyyyMMdd}.csv");
}).RequireAuthorization();

app.MapGet("/api/relatorios/vencimento", async (HttpContext ctx, IConfiguration cfg) =>
{
    var qs = ctx.Request.Query;
    var from = qs["from"].ToString();
    var to   = qs["to"].ToString();
    var page = int.TryParse(qs["page"], out var p) ? Math.Max(1,p) : 1;
    var pageSize = int.TryParse(qs["pageSize"], out var ps) ? Math.Clamp(ps,1,200) : 10;

    using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));

    var sqlCount = @"
        SELECT COUNT(*) 
        FROM (
          SELECT CONVERT(date, e.dtVencimento) AS Dia
          FROM Emails e
          JOIN Email_Cliente ec ON e.Email_Cliente_Id = ec.Id
          JOIN Cliente c ON ec.cliente_id = c.Cliente_Id
          WHERE e.dtEnvio >= @from AND e.dtEnvio < DATEADD(DAY,1,@to)
          /**andEmpresa**/
          GROUP BY CONVERT(date, e.dtVencimento)
        ) x;";

    var sql = @"
        WITH X AS (
          SELECT 
            CONVERT(date, e.dtVencimento) AS Dia,
            COUNT(*) AS Total,
            SUM(CASE WHEN e.StatusEnvio=12 THEN 1 ELSE 0 END) AS Entregues,
            SUM(CASE WHEN e.StatusEnvio=14 THEN 1 ELSE 0 END) AS Abertos,
            SUM(CASE WHEN e.StatusEnvio=13 THEN 1 ELSE 0 END) AS Cliques,
            SUM(CASE WHEN e.StatusEnvio BETWEEN 21 AND 29 THEN 1 ELSE 0 END) AS Falhas
          FROM Emails e
          JOIN Email_Cliente ec ON e.Email_Cliente_Id = ec.Id
          JOIN Cliente c ON ec.cliente_id = c.Cliente_Id
          WHERE e.dtEnvio >= @from AND e.dtEnvio < DATEADD(DAY,1,@to)
          /**andEmpresa**/
          GROUP BY CONVERT(date, e.dtVencimento)
        )
        SELECT * FROM X
        ORDER BY Dia DESC
        OFFSET (@page-1)*@pageSize ROWS FETCH NEXT @pageSize ROWS ONLY;";

    var isAdmin = ctx.User?.IsInRole("admin") == true;
    var empresaId = GetEmpresaIdClaim(ctx.User);
    if (!isAdmin && empresaId.HasValue)
    {
        sqlCount = sqlCount.Replace("/**andEmpresa**/", " AND c.Cliente_Id = @empresaId");
        sql = sql.Replace("/**andEmpresa**/", " AND c.Cliente_Id = @empresaId");
    }
    else
    {
        sqlCount = sqlCount.Replace("/**andEmpresa**/", "");
        sql = sql.Replace("/**andEmpresa**/", "");
    }

    var total = await conn.ExecuteScalarAsync<int>(sqlCount, new { from, to, empresaId });
    var items = await conn.QueryAsync(sql, new { from, to, page, pageSize, empresaId });
    return Results.Ok(new { items, total, page, pageSize });
}).RequireAuthorization();

app.MapGet("/api/relatorios/vencimento/export", async (HttpContext ctx, IConfiguration cfg) =>
{
    var qs = ctx.Request.Query;
    var from = qs["from"].ToString();
    var to   = qs["to"].ToString();

    using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    var sql = @"
      SELECT 
        CONVERT(date, e.dtVencimento) AS Dia,
        COUNT(*) AS Total,
        SUM(CASE WHEN e.StatusEnvio=12 THEN 1 ELSE 0 END) AS Entregues,
        SUM(CASE WHEN e.StatusEnvio=14 THEN 1 ELSE 0 END) AS Abertos,
        SUM(CASE WHEN e.StatusEnvio=13 THEN 1 ELSE 0 END) AS Cliques,
        SUM(CASE WHEN e.StatusEnvio BETWEEN 21 AND 29 THEN 1 ELSE 0 END) AS Falhas
      FROM Emails e
      JOIN Email_Cliente ec ON e.Email_Cliente_Id = ec.Id
      JOIN Cliente c ON ec.cliente_id = c.Cliente_Id
      WHERE e.dtEnvio >= @from AND e.dtEnvio < DATEADD(DAY,1,@to)
      /**andEmpresa**/
      GROUP BY CONVERT(date, e.dtVencimento)
      ORDER BY Dia DESC;";
    var isAdmin = ctx.User?.IsInRole("admin") == true;
    var empresaId = GetEmpresaIdClaim(ctx.User);
    if (!isAdmin && empresaId.HasValue) sql = sql.Replace("/**andEmpresa**/", " AND c.Cliente_Id = @empresaId");
    else sql = sql.Replace("/**andEmpresa**/", "");
    var rows = await conn.QueryAsync(sql, new { from, to, empresaId });

    var sb = new System.Text.StringBuilder();
    sb.AppendLine("Vencimento;Total;Entregues;Abertos;Cliques;Falhas");
    foreach(var r in rows)
      sb.AppendLine($"{((DateTime)r.Dia):yyyy-MM-dd};{r.Total};{r.Entregues};{r.Abertos};{r.Cliques};{r.Falhas}");
    var bytes = System.Text.Encoding.UTF8.GetBytes(sb.ToString());
    return Results.File(bytes, "text/csv; charset=utf-8", $"vencimento_{DateTime.UtcNow:yyyyMMdd}.csv");
}).RequireAuthorization();

app.MapGet("/api/relatorios/remessa", async (HttpContext ctx, IConfiguration cfg) =>
{
    var qs = ctx.Request.Query;
    var from = qs["from"].ToString();
    var to   = qs["to"].ToString();
    var q    = qs["q"].ToString()?.Trim(); // nome ou somente dÃ­gitos da remessa
    var page = int.TryParse(qs["page"], out var p) ? Math.Max(1,p) : 1;
    var pageSize = int.TryParse(qs["pageSize"], out var ps) ? Math.Clamp(ps,1,200) : 10;

    using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));

    var where = "WHERE e.dtEnvio >= @from AND e.dtEnvio < DATEADD(DAY,1,@to)";
    if (!string.IsNullOrEmpty(q))
    {
        // se sÃ³ nÃºmeros => busca por â€œremessaâ€ dentro do nome
        var onlyDigits = new string(q.Where(char.IsDigit).ToArray());
        if (!string.IsNullOrEmpty(onlyDigits))
            where += " AND ea.Arquivo_Nome LIKE '%' + @onlyDigits + '%'";
        else
            where += " AND ea.Arquivo_Nome LIKE '%' + @q + '%'";
    }

    // Restringe por operadora se nÃ£o for admin
    var isAdmin = ctx.User?.IsInRole("admin") == true;
    var empresaId = GetEmpresaIdClaim(ctx.User);
    if (!isAdmin && empresaId.HasValue)
        where += " AND EXISTS (SELECT 1 FROM Email_Cliente ec2 JOIN Emails e2 ON e2.Email_Cliente_Id=ec2.Id WHERE e2.Arquivo_id = ea.Arquivo_Id AND ec2.cliente_id = @empresaId)";

    var sqlCount = $@"
      SELECT COUNT(*) FROM (
        SELECT ea.Arquivo_Id
        FROM Emails e
        JOIN Email_Arquivo ea ON e.Arquivo_id = ea.Arquivo_Id
        {where}
        GROUP BY ea.Arquivo_Id
      ) x;";

    var sql = $@"
      WITH X AS (
        SELECT 
          ea.Arquivo_Id,
          ea.Arquivo_Nome,
          MAX(e.dtVencimento) AS UltimoVenc,
          MAX(ea.Arquivo_Quant) AS Arquivo_Quant,
          COUNT(*) AS Enviados,
          SUM(CASE WHEN e.StatusEnvio=12 THEN 1 ELSE 0 END) AS Entregues,
          SUM(CASE WHEN e.StatusEnvio=14 THEN 1 ELSE 0 END) AS Abertos,
          SUM(CASE WHEN e.StatusEnvio=13 THEN 1 ELSE 0 END) AS Cliques,
          SUM(CASE WHEN e.StatusEnvio BETWEEN 21 AND 29 THEN 1 ELSE 0 END) AS Falhas
        FROM Emails e
        JOIN Email_Arquivo ea ON e.Arquivo_id = ea.Arquivo_Id
        {where}
        GROUP BY ea.Arquivo_Id, ea.Arquivo_Nome
      )
      SELECT * FROM X
      ORDER BY UltimoVenc DESC, Arquivo_Id DESC
      OFFSET (@page-1)*@pageSize ROWS FETCH NEXT @pageSize ROWS ONLY;";

    var total = await conn.ExecuteScalarAsync<int>(sqlCount, new { from, to, q, onlyDigits = new string((q??"").Where(char.IsDigit).ToArray()), empresaId });
    var items = await conn.QueryAsync(sql, new { from, to, q, onlyDigits = new string((q??"").Where(char.IsDigit).ToArray()), page, pageSize, empresaId });

    return Results.Ok(new { items, total, page, pageSize });
}).RequireAuthorization();

app.MapGet("/api/relatorios/remessa/export", async (HttpContext ctx, IConfiguration cfg) =>
{
    var qs = ctx.Request.Query;
    var from = qs["from"].ToString();
    var to   = qs["to"].ToString();
    var q    = qs["q"].ToString()?.Trim();

    using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));

    var where = "WHERE e.dtEnvio >= @from AND e.dtEnvio < DATEADD(DAY,1,@to)";
    if (!string.IsNullOrEmpty(q))
    {
        var onlyDigits = new string(q.Where(char.IsDigit).ToArray());
        if (!string.IsNullOrEmpty(onlyDigits))
            where += " AND ea.Arquivo_Nome LIKE '%' + @onlyDigits + '%'";
        else
            where += " AND ea.Arquivo_Nome LIKE '%' + @q + '%'";
    }

    var isAdmin2 = ctx.User?.IsInRole("admin") == true;
    var empresaId2 = GetEmpresaIdClaim(ctx.User);
    if (!isAdmin2 && empresaId2.HasValue)
        where += " AND EXISTS (SELECT 1 FROM Email_Cliente ec2 JOIN Emails e2 ON e2.Email_Cliente_Id=ec2.Id WHERE e2.Arquivo_id = ea.Arquivo_Id AND ec2.cliente_id = @empresaId)";

    var sql = $@"
      SELECT 
        ea.Arquivo_Nome,
        MAX(e.dtVencimento) AS UltimoVenc,
        MAX(ea.Arquivo_Quant) AS Arquivo_Quant,
        COUNT(*) AS Enviados,
        SUM(CASE WHEN e.StatusEnvio=12 THEN 1 ELSE 0 END) AS Entregues,
        SUM(CASE WHEN e.StatusEnvio=14 THEN 1 ELSE 0 END) AS Abertos,
        SUM(CASE WHEN e.StatusEnvio=13 THEN 1 ELSE 0 END) AS Cliques,
        SUM(CASE WHEN e.StatusEnvio BETWEEN 21 AND 29 THEN 1 ELSE 0 END) AS Falhas
      FROM Emails e
      JOIN Email_Arquivo ea ON e.Arquivo_id = ea.Arquivo_Id
      {where}
      GROUP BY ea.Arquivo_Nome
      ORDER BY UltimoVenc DESC;";

    var rows = await conn.QueryAsync(sql, new { from, to, q, onlyDigits = new string((q??"").Where(char.IsDigit).ToArray()), empresaId = empresaId2 });

    var sb = new System.Text.StringBuilder();
    sb.AppendLine("Arquivo;UltimoVenc;QtdArquivo;Enviados;Entregues;Abertos;Cliques;Falhas");
    foreach(var r in rows)
      sb.AppendLine($"{r.Arquivo_Nome};{((DateTime?)r.UltimoVenc)?.ToString("yyyy-MM-dd")};{r.Arquivo_Quant};{r.Enviados};{r.Entregues};{r.Abertos};{r.Cliques};{r.Falhas}");

    var bytes = System.Text.Encoding.UTF8.GetBytes(sb.ToString());
    return Results.File(bytes, "text/csv; charset=utf-8", $"remessas_{DateTime.UtcNow:yyyyMMdd}.csv");
}).RequireAuthorization();

app.MapGet("/api/relatorios/remessa/itens", async (HttpContext ctx, IConfiguration cfg) =>
{
    var qs = ctx.Request.Query;
    int? arquivoId = int.TryParse(qs["arquivoId"], out var id) ? id : (int?)null;
    var page = int.TryParse(qs["page"], out var p) && p > 0 ? p : 1;
    var pageSize = int.TryParse(qs["pageSize"], out var ps) && ps > 0 ? Math.Min(ps, 500) : 200;
    var offset = (page - 1) * pageSize;

    if (arquivoId is null) return Results.BadRequest("arquivoId Ã© obrigatÃ³rio.");

    using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));

    var sqlCount = @"
    SELECT COUNT(*)
    FROM Emails e
    JOIN Email_Cliente ec ON e.Email_Cliente_Id = ec.Id
    JOIN Email_Arquivo ea ON e.Arquivo_id = ea.Arquivo_Id
    JOIN Cliente c ON ec.cliente_id = c.Cliente_Id
    WHERE ea.Arquivo_Id = @arquivoId /**andEmpresa**/;";

    var sqlPage = @"
    SELECT 
        e.X_Id_Message,
        e.dtEnvio,
        e.dtVencimento,
        e.StatusEnvio,
        ea.Arquivo_Id,
        ea.Arquivo_Nome,
        ea.Arquivo_Quant,
        ec.codigo,
        ec.email,
        ec.nome,
        c.Cliente_NickName
    FROM Emails e
    JOIN Email_Cliente ec ON e.Email_Cliente_Id = ec.Id
    JOIN Email_Arquivo ea ON e.Arquivo_id = ea.Arquivo_Id
    JOIN Cliente c ON ec.cliente_id = c.Cliente_Id
    WHERE ea.Arquivo_Id = @arquivoId /**andEmpresa**/
    ORDER BY e.dtEnvio DESC, e.X_Id_Message DESC
    OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY;";
    var isAdmin = ctx.User?.IsInRole("admin") == true;
    var empresaId = GetEmpresaIdClaim(ctx.User);
    if (!isAdmin && empresaId.HasValue)
    {
        sqlCount = sqlCount.Replace("/**andEmpresa**/", " AND c.Cliente_Id = @empresaId");
        sqlPage = sqlPage.Replace("/**andEmpresa**/", " AND c.Cliente_Id = @empresaId");
    }
    else
    {
        sqlCount = sqlCount.Replace("/**andEmpresa**/", "");
        sqlPage = sqlPage.Replace("/**andEmpresa**/", "");
    }

    var total = await conn.ExecuteScalarAsync<int>(sqlCount, new { arquivoId, empresaId });
    var items = await conn.QueryAsync(sqlPage, new { arquivoId, offset, pageSize, empresaId });

    return Results.Ok(new { items, total, page, pageSize });
}).RequireAuthorization();

app.MapGet("/api/relatorios/remessa/export-detalhes", async (HttpContext ctx, IConfiguration cfg) =>
{
var qs = ctx.Request.Query;
if (!int.TryParse(qs["arquivoId"], out var arquivoId) || arquivoId <= 0)
return Results.BadRequest("arquivoId Ã© obrigatÃ³rio.");
await using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
await conn.OpenAsync();

var sql = @"
    SELECT 
        e.X_Id_Message,
        e.dtEnvio,
        e.dtVencimento,
        e.StatusEnvio,
        ea.Arquivo_Nome,
        ea.Arquivo_Quant,
        ec.codigo,
        ec.email,
        ec.nome,
        c.Cliente_NickName
    FROM Emails e
    JOIN Email_Cliente ec ON e.Email_Cliente_Id = ec.Id
    JOIN Email_Arquivo ea ON e.Arquivo_id = ea.Arquivo_Id
    JOIN Cliente c ON ec.cliente_id = c.Cliente_Id
    WHERE ea.Arquivo_Id = @arquivoId
    ORDER BY e.dtEnvio DESC, e.X_Id_Message DESC;";

var rows = (await conn.QueryAsync(sql, new { arquivoId })).ToList();

// Nome do arquivo para o nome do CSV
var rawName = rows.FirstOrDefault()?.Arquivo_Nome as string ?? $"arquivo_{arquivoId}";
var invalid = System.IO.Path.GetInvalidFileNameChars();
var safeBase = new string((rawName ?? "").Trim().Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
if (string.IsNullOrWhiteSpace(safeBase)) safeBase = $"arquivo_{arquivoId}";
if (safeBase.Length > 120) safeBase = safeBase[..120];
var fileName = $"{safeBase}_{DateTime.UtcNow:yyyyMMdd}.csv";

// De-para de StatusEnvio (padrÃ£o global)
static string MapStatusName(int code)
{
    return code switch
    {
        11 => "processed",
        12 => "delivered",
        13 => "click",
        14 => "open",
        21 => "bounce",
        22 => "deferred",
        23 => "dropped",
        24 => "enabled",
        25 => "group_resubscribe",
        26 => "group_unsubscribe",
        27 => "spam_report",
        28 => "unsubscribe",
        0  => "standby",
        _  => "standby"
    };
}

// Monta CSV (UTF-8)
var sb = new System.Text.StringBuilder();
sb.AppendLine("Obrigacao/Notificacao;Envio;Vencimento;Status;Codigo;Nome;Email;Arquivo;Qtd.Arquivo;Empresa");

foreach (var r in rows)
{
    int code = 0;
    try { code = (int)r.StatusEnvio; } catch { }

    var statusLabel = $"{code} - {MapStatusName(code)}";
    string envio = r.dtEnvio is DateTime de ? de.ToString("yyyy-MM-dd HH:mm:ss") : "-";
    string venc = r.dtVencimento is DateTime dv ? dv.ToString("yyyy-MM-dd") : "-";

    static string San(object v) => (v?.ToString() ?? "").Replace("\r", " ").Replace("\n", " ").Replace(";", " ").Trim();

    var line = string.Join(";",
        San(r.X_Id_Message),
        envio,
        venc,
        San(statusLabel),
        San(r.codigo),
        San(r.nome),
        San(r.email),
        San(r.Arquivo_Nome),
        San(r.Arquivo_Quant),
        San(r.Cliente_NickName)
    );
    sb.AppendLine(line);
}

var bytes = System.Text.Encoding.UTF8.GetBytes(sb.ToString());
ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{fileName}\"";
return Results.File(bytes, "text/csv; charset=utf-8", fileName);
});

// Resumo 30 dias (entregues, abertos, cliques, falhas) com filtro por operadora
app.MapGet("/api/relatorios/resumo-30", async (HttpContext ctx, IConfiguration cfg) =>
{
    var qs = ctx.Request.Query;
    int? empresaIdParam = int.TryParse(qs["empresaId"], out var id) ? id : (int?)null;
    var isAdmin = ctx.User?.IsInRole("admin") == true;
    var empresaIdClaim = GetEmpresaIdClaim(ctx.User);
    var empresaId = (!isAdmin && empresaIdClaim.HasValue) ? empresaIdClaim : empresaIdParam;

    await using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    var sql = @"
        SELECT 
            COUNT(*) AS Total,
            SUM(CASE WHEN e.StatusEnvio = 12 THEN 1 ELSE 0 END) AS Entregues,
            SUM(CASE WHEN e.StatusEnvio = 14 THEN 1 ELSE 0 END) AS Abertos,
            SUM(CASE WHEN e.StatusEnvio = 13 THEN 1 ELSE 0 END) AS Cliques,
            SUM(CASE WHEN e.StatusEnvio BETWEEN 21 AND 29 THEN 1 ELSE 0 END) AS Falhas
        FROM Emails e
        JOIN Email_Cliente ec ON e.Email_Cliente_Id = ec.Id
        JOIN Cliente c ON ec.cliente_id = c.Cliente_Id
        WHERE e.dtEnvio >= DATEADD(DAY, -30, CAST(GETDATE() AS DATE))
        /**andEmpresa**/";
    if (empresaId.HasValue) sql = sql.Replace("/**andEmpresa**/", " AND c.Cliente_Id = @empresaId");
    else sql = sql.Replace("/**andEmpresa**/", "");
    var row = await cn.QueryFirstOrDefaultAsync(sql, new { empresaId });
    return Results.Ok(new {
        total = (int?)row?.Total ?? 0,
        entregues = (int?)row?.Entregues ?? 0,
        abertos = (int?)row?.Abertos ?? 0,
        cliques = (int?)row?.Cliques ?? 0,
        falhas = (int?)row?.Falhas ?? 0,
    });
}).RequireAuthorization();

// Lista paginada de insucessos (falhas) com filtros [legacy - mantida apenas para referÃªncia]
app.MapGet("/api/relatorios/insucesso-legacy", async (HttpContext ctx, IConfiguration cfg) =>
{
    var qs = ctx.Request.Query;
    var from = DateTime.TryParse(qs["from"], out var f) ? f.Date : DateTime.Today.AddDays(-30);
    var to = DateTime.TryParse(qs["to"], out var t) ? t.Date.AddDays(1) : DateTime.Today.AddDays(1);
    var page = int.TryParse(qs["page"], out var p) ? Math.Max(1,p) : 1;
    var pageSize = int.TryParse(qs["pageSize"], out var ps) ? Math.Clamp(ps,1,500) : 50;
    int? empresaIdParam = int.TryParse(qs["empresaId"], out var id) ? id : (int?)null;

    var isAdmin = ctx.User?.IsInRole("admin") == true;
    var empresaIdClaim = GetEmpresaIdClaim(ctx.User);
    var empresaId = (!isAdmin && empresaIdClaim.HasValue) ? empresaIdClaim : empresaIdParam;

    using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));

    var sqlCount = @"
        SELECT COUNT_BIG(*)
        FROM Emails e WITH (NOLOCK)
        WHERE e.dtEnvio >= @from AND e.dtEnvio < @to
          AND e.StatusEnvio BETWEEN 21 AND 29
          AND (@empresaId IS NULL OR EXISTS (
                SELECT 1 FROM Email_Cliente ec WITH (NOLOCK)
                WHERE ec.Id = e.Email_Cliente_Id AND ec.cliente_id = @empresaId
          ));";

    var sqlPage = @"
        SELECT TOP (@pageSize)
            e.X_Id_Message,
            e.dtEnvio,
            e.dtVencimento,
            e.StatusEnvio,
            ea.Arquivo_Nome,
            ea.Arquivo_Quant,
            ec.codigo,
            ec.email,
            ec.nome,
            c.Cliente_NickName
        FROM (
            SELECT e.X_Id_Message, e.dtEnvio, e.Email_Cliente_Id, e.Arquivo_id, e.dtVencimento, e.StatusEnvio,
                   ROW_NUMBER() OVER (ORDER BY e.dtEnvio DESC, e.X_Id_Message DESC) AS rn
            FROM Emails e WITH (NOLOCK)
            WHERE e.dtEnvio >= @from AND e.dtEnvio < @to
              AND e.StatusEnvio BETWEEN 21 AND 29
              AND (@empresaId IS NULL OR EXISTS (
                   SELECT 1 FROM Email_Cliente ecx WITH (NOLOCK)
                   WHERE ecx.Id = e.Email_Cliente_Id AND ecx.cliente_id = @empresaId))
        ) E
        JOIN Email_Cliente ec WITH (NOLOCK) ON E.Email_Cliente_Id = ec.Id
        JOIN Email_Arquivo ea WITH (NOLOCK) ON E.Arquivo_id = ea.Arquivo_Id
        JOIN Cliente c WITH (NOLOCK) ON ec.cliente_id = c.Cliente_Id
        WHERE E.rn > (@page-1)*@pageSize
        ORDER BY E.rn;";

    var total = await cn.ExecuteScalarAsync<long>(new CommandDefinition(sqlCount, new { from, to, empresaId }, commandTimeout: 60));
    var items = await cn.QueryAsync(new CommandDefinition(sqlPage, new { from, to, empresaId, page, pageSize }, commandTimeout: 90));
    return Results.Ok(new { items, total, page, pageSize });
}).RequireAuthorization();

// Exporta todas as falhas dos Ãºltimos 30 dias (CSV), com filtro por operadora
app.MapGet("/api/relatorios/falhas/export-30", async (HttpContext ctx, IConfiguration cfg) =>
{
    var qs = ctx.Request.Query;
    // PerÃ­odo opcional (default 30 dias)
    DateTime to = DateTime.TryParse(qs["to"], out var t) ? t.Date.AddDays(1) : DateTime.Today.AddDays(1);
    DateTime from = DateTime.TryParse(qs["from"], out var f) ? f.Date : to.Date.AddDays(-30);
    if (from >= to) from = to.AddDays(-30);

    int? empresaIdParam = int.TryParse(qs["empresaId"], out var id) ? id : (int?)null;
    var isAdmin = ctx.User?.IsInRole("admin") == true;
    var empresaIdClaim = GetEmpresaIdClaim(ctx.User);
    var empresaId = (!isAdmin && empresaIdClaim.HasValue) ? empresaIdClaim : empresaIdParam;

    await using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    await cn.OpenAsync();

    // CSV
    static string MapStatusName(int code) => code switch { 12 => "Entregue", 13 => "Clique", 14 => "Aberto", _ when code >= 21 && code <= 29 => "Falha", _ => "Aguardando" };
    var sb = new System.Text.StringBuilder();
    sb.AppendLine("Obrigacao/Notificacao;Envio;Vencimento;Status;Codigo;Nome;Email;Arquivo;Qtd.Arquivo;Empresa");

    // Consulta em janelas diÃ¡rias para evitar timeouts em massas muito grandes
    for (var day = from.Date; day < to.Date; day = day.AddDays(1))
    {
        var sqlDay = @"
            ;WITH E AS (
                SELECT e.X_Id_Message, e.dtEnvio, e.dtVencimento, e.StatusEnvio, e.Arquivo_id, e.Email_Cliente_Id
                FROM Emails e WITH (NOLOCK)
                WHERE e.dtEnvio >= @day AND e.dtEnvio < DATEADD(DAY, 1, @day)
                  AND e.StatusEnvio BETWEEN 21 AND 29
            )
            SELECT 
                E.X_Id_Message,
                E.dtEnvio,
                E.dtVencimento,
                E.StatusEnvio,
                ea.Arquivo_Nome,
                ea.Arquivo_Quant,
                ec.codigo,
                ec.email,
                ec.nome,
                c.Cliente_NickName
            FROM E
            JOIN Email_Cliente ec WITH (NOLOCK) ON E.Email_Cliente_Id = ec.Id
            JOIN Email_Arquivo ea WITH (NOLOCK) ON E.Arquivo_id = ea.Arquivo_Id
            JOIN Cliente c WITH (NOLOCK) ON ec.cliente_id = c.Cliente_Id
            /**whereEmpresa**/
            ORDER BY E.dtEnvio DESC, E.X_Id_Message DESC";

        if (empresaId.HasValue)
            sqlDay = sqlDay.Replace("/**whereEmpresa**/", "WHERE c.Cliente_Id = @empresaId");
        else
            sqlDay = sqlDay.Replace("/**whereEmpresa**/", "");

        var rows = await cn.QueryAsync(new CommandDefinition(sqlDay, new { day, empresaId }, commandTimeout: 60));
        foreach (var r in rows)
        {
            int code = 0; try { code = (int)r.StatusEnvio; } catch { }
            var statusLabel = $"{code} - {MapStatusName(code)}";
            string envio = r.dtEnvio is DateTime de ? de.ToString("yyyy-MM-dd HH:mm:ss") : "-";
            string venc = r.dtVencimento is DateTime dv ? dv.ToString("yyyy-MM-dd") : "-";
            static string San(object v) => (v?.ToString() ?? "").Replace("\r", " ").Replace("\n", " ").Replace(";", " ").Trim();
            sb.AppendLine(string.Join(";",
                San(r.X_Id_Message), envio, venc, San(statusLabel), San(r.codigo), San(r.nome), San(r.email), San(r.Arquivo_Nome), San(r.Arquivo_Quant), San(r.Cliente_NickName)));
        }
    }

    var bytes = System.Text.Encoding.UTF8.GetBytes(sb.ToString());
    var fileName = $"falhas_30d_{DateTime.UtcNow:yyyyMMdd}.csv";
    ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{fileName}\"";
    return Results.File(bytes, "text/csv; charset=utf-8", fileName);
}).RequireAuthorization();

// Export CSV de Insucessos por perÃ­odo (from/to) e operadora (opcional)
app.MapGet("/api/relatorios/insucesso/export", async (HttpContext ctx, IConfiguration cfg) =>
{
    var qs = ctx.Request.Query;
    var from = DateTime.TryParse(qs["from"], out var f) ? f.Date : DateTime.Today.AddDays(-30);
    var to   = DateTime.TryParse(qs["to"], out var t) ? t.Date : DateTime.Today;
    int? empresaIdParam = int.TryParse(qs["empresaId"], out var id) ? id : (int?)null;

    var isAdmin = ctx.User?.IsInRole("admin") == true;
    var empresaIdClaim = GetEmpresaIdClaim(ctx.User);
    var empresaId = (!isAdmin && empresaIdClaim.HasValue) ? empresaIdClaim : empresaIdParam;

    static string MapStatusName(int code)
    {
        return code switch
        {
            11 => "processed",
            12 => "delivered",
            13 => "click",
            14 => "open",
            21 => "bounce",
            22 => "deferred",
            23 => "dropped",
            24 => "enabled",
            25 => "group_resubscribe",
            26 => "group_unsubscribe",
            27 => "spam_report",
            28 => "unsubscribe",
            0  => "standby",
            _  => "standby"
        };
    }

    await using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    await cn.OpenAsync();

    var sb = new System.Text.StringBuilder();
    sb.AppendLine("Obrigacao/Notificacao;Envio;Vencimento;Status;Codigo;Nome;Email;Arquivo;Qtd.Arquivo;Empresa");

    for (var day = from; day <= to; day = day.AddDays(1))
    {
        var sqlDay = @"
            ;WITH E AS (
                SELECT e.X_Id_Message, e.dtEnvio, e.dtVencimento, e.StatusEnvio, e.Arquivo_id, e.Email_Cliente_Id
                FROM Emails e WITH (NOLOCK)
                WHERE e.dtEnvio >= @day AND e.dtEnvio < DATEADD(DAY, 1, @day)
                  AND e.StatusEnvio BETWEEN 21 AND 29
            )
            SELECT 
                E.X_Id_Message,
                E.dtEnvio,
                E.dtVencimento,
                E.StatusEnvio,
                ea.Arquivo_Nome,
                ea.Arquivo_Quant,
                ec.codigo,
                ec.email,
                ec.nome,
                c.Cliente_NickName
            FROM E
            JOIN Email_Cliente ec WITH (NOLOCK) ON E.Email_Cliente_Id = ec.Id
            JOIN Email_Arquivo ea WITH (NOLOCK) ON E.Arquivo_id = ea.Arquivo_Id
            JOIN Cliente c WITH (NOLOCK) ON ec.cliente_id = c.Cliente_Id
            /**whereEmpresa**/
            ORDER BY E.dtEnvio DESC, E.X_Id_Message DESC";

        if (empresaId.HasValue) sqlDay = sqlDay.Replace("/**whereEmpresa**/", "WHERE c.Cliente_Id = @empresaId");
        else sqlDay = sqlDay.Replace("/**whereEmpresa**/", "");

        var rows = await cn.QueryAsync(new CommandDefinition(sqlDay, new { day, empresaId }, commandTimeout: 60));
        foreach (var r in rows)
        {
            int code = 0; try { code = (int)r.StatusEnvio; } catch { }
            var statusLabel = MapStatusName(code);
            string envio = r.dtEnvio is DateTime de ? de.ToString("yyyy-MM-dd HH:mm:ss") : "-";
            string venc  = r.dtVencimento is DateTime dv ? dv.ToString("yyyy-MM-dd") : "-";
            static string San(object v) => (v?.ToString() ?? "").Replace("\r", " ").Replace("\n", " ").Replace(";", " ").Trim();
            sb.AppendLine(string.Join(";",
              San(r.X_Id_Message), envio, venc, San(statusLabel), San(r.codigo), San(r.nome), San(r.email), San(r.Arquivo_Nome), San(r.Arquivo_Quant), San(r.Cliente_NickName)));
        }
    }

    var bytes = System.Text.Encoding.UTF8.GetBytes(sb.ToString());
    var fileName = $"insucessos_{DateTime.UtcNow:yyyyMMdd}.csv";
    ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{fileName}\"";
    return Results.File(bytes, "text/csv; charset=utf-8", fileName);
}).RequireAuthorization();

// DicionÃ¡rio de clientes (id -> nome)
app.MapGet("/api/clientes/map", async (IConfiguration cfg) =>
{
    await using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    var rows = await cn.QueryAsync("SELECT Cliente_Id AS Id, Cliente_NickName AS Nome FROM Cliente");
    return Results.Ok(rows);
}).RequireAuthorization();

// Auth: fluxo de recuperaÃ§Ã£o e troca de senha
app.MapPost("/api/auth/forgot-legacy", async (ForgotPasswordRequest? request, IConfiguration cfg) =>
{
    if (request?.Email is null || string.IsNullOrWhiteSpace(request.Email))
        return Results.BadRequest("Email invÃ¡lido.");

    await using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    var row = await conn.QueryFirstOrDefaultAsync("SELECT Senha_Id FROM Senha WHERE Senha_email = @Email AND Senha_Status = 1", new { request.Email });
    if (row is null) return Results.Ok(); // nÃ£o revela existÃªncia

    var code = new Random().Next(100000, 999999);
    await conn.ExecuteAsync("UPDATE Senha SET Senha_Codigo = @code WHERE Senha_Id = @id", new { code, id = (int)row.Senha_Id });


    return Results.Ok();
});

app.MapPost("/api/auth/reset-legacy", async (HttpRequest req, IConfiguration cfg) =>
{
    var body = await new StreamReader(req.Body).ReadToEndAsync();
    var data = JsonSerializer.Deserialize<ResetPasswordRequest>(body);
    if (data is null || string.IsNullOrWhiteSpace(data.Email) || string.IsNullOrWhiteSpace(data.Code) || string.IsNullOrWhiteSpace(data.NewPassword))
        return Results.BadRequest("Dados invÃ¡lidos.");

    var newPwd = data.NewPassword.Trim();
    if (newPwd.Length > 10) newPwd = newPwd.Substring(0,10); // nchar(10)

    await using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    if (!int.TryParse(data.Code, out var code)) return Results.BadRequest("CÃ³digo invÃ¡lido.");
    var ok = await conn.ExecuteAsync(@"UPDATE Senha SET Senha_Senha = @newPwd, Senha_Codigo = NULL
                                       WHERE Senha_email = @Email AND Senha_Codigo = @Code AND Senha_Status = 1",
                                       new { Email = data.Email, Code = code, newPwd });
    if (ok == 0) return Results.BadRequest("CÃ³digo invÃ¡lido ou expirado.");
    return Results.Ok();
});

app.MapPost("/api/auth/change-password", async (HttpContext ctx, IConfiguration cfg) =>
{
    if (!ctx.User?.Identity?.IsAuthenticated ?? true) return Results.Unauthorized();
    var body = await new StreamReader(ctx.Request.Body).ReadToEndAsync();
    var data = JsonSerializer.Deserialize<ChangePasswordRequest>(body);
    if (data is null || string.IsNullOrWhiteSpace(data.OldPassword) || string.IsNullOrWhiteSpace(data.NewPassword))
        return Results.BadRequest("Dados invÃ¡lidos.");

    var email = ctx.User.FindFirst(ClaimTypes.Name)?.Value;
    await using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    var current = await conn.QueryFirstOrDefaultAsync<string>("SELECT LTRIM(RTRIM(Senha_Senha)) FROM Senha WHERE Senha_email = @email AND Senha_Status = 1", new { email });
    if (current is null || !string.Equals(current.Trim(), data.OldPassword.Trim(), StringComparison.Ordinal))
        return Results.BadRequest("Senha atual incorreta.");

    var newPwd = data.NewPassword.Trim();
    if (newPwd.Length > 10) newPwd = newPwd.Substring(0,10);
    await conn.ExecuteAsync("UPDATE Senha SET Senha_Senha = @newPwd WHERE Senha_email = @email", new { newPwd, email });
    return Results.Ok();
}).RequireAuthorization();

// Lista paginada de insucessos (falhas) com filtros
app.MapGet("/api/relatorios/insucesso", async (HttpContext ctx, IConfiguration cfg) =>
{
    var qs = ctx.Request.Query;
    var from = DateTime.TryParse(qs["from"], out var f) ? f.Date : DateTime.Today.AddDays(-30);
    var to = DateTime.TryParse(qs["to"], out var t) ? t.Date.AddDays(1) : DateTime.Today.AddDays(1);
    var page = int.TryParse(qs["page"], out var p) ? Math.Max(1,p) : 1;
    var pageSize = int.TryParse(qs["pageSize"], out var ps) ? Math.Clamp(ps,1,500) : 50;
    int? empresaIdParam = int.TryParse(qs["empresaId"], out var id) ? id : (int?)null;

    var isAdmin = ctx.User?.IsInRole("admin") == true;
    var empresaIdClaim = GetEmpresaIdClaim(ctx.User);
    var empresaId = (!isAdmin && empresaIdClaim.HasValue) ? empresaIdClaim : empresaIdParam;

    using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));

    // COUNT rÃ¡pido com EXISTS para empresa
    var sqlCount = @"
        SELECT COUNT_BIG(*)
        FROM Emails e WITH (NOLOCK)
        WHERE e.dtEnvio >= @from AND e.dtEnvio < @to
          AND e.StatusEnvio BETWEEN 21 AND 29
          AND (@empresaId IS NULL OR EXISTS (
                SELECT 1 FROM Email_Cliente ec WITH (NOLOCK)
                WHERE ec.Id = e.Email_Cliente_Id AND ec.cliente_id = @empresaId
          ));";

    // PÃ¡gina via ROW_NUMBER para evitar JOINs no conjunto completo
    var sqlPage = @"
        SELECT TOP (@pageSize)
            e.X_Id_Message,
            e.dtEnvio,
            e.dtVencimento,
            e.StatusEnvio,
            ea.Arquivo_Nome,
            ea.Arquivo_Quant,
            ec.codigo,
            ec.email,
            ec.nome,
            c.Cliente_NickName
        FROM (
            SELECT e.X_Id_Message, e.dtEnvio, e.Email_Cliente_Id, e.Arquivo_id, e.dtVencimento, e.StatusEnvio,
                   ROW_NUMBER() OVER (ORDER BY e.dtEnvio DESC, e.X_Id_Message DESC) AS rn
            FROM Emails e WITH (NOLOCK)
            WHERE e.dtEnvio >= @from AND e.dtEnvio < @to
              AND e.StatusEnvio BETWEEN 21 AND 29
              AND (@empresaId IS NULL OR EXISTS (
                   SELECT 1 FROM Email_Cliente ecx WITH (NOLOCK)
                   WHERE ecx.Id = e.Email_Cliente_Id AND ecx.cliente_id = @empresaId))
        ) E
        JOIN Email_Cliente ec WITH (NOLOCK) ON E.Email_Cliente_Id = ec.Id
        JOIN Email_Arquivo ea WITH (NOLOCK) ON E.Arquivo_id = ea.Arquivo_Id
        JOIN Cliente c WITH (NOLOCK) ON ec.cliente_id = c.Cliente_Id
        WHERE E.rn > (@page-1)*@pageSize
        ORDER BY E.rn;";

    var total = await cn.ExecuteScalarAsync<long>(new CommandDefinition(sqlCount, new { from, to, empresaId }, commandTimeout: 60));
    var items = await cn.QueryAsync(new CommandDefinition(sqlPage, new { from, to, empresaId, page, pageSize }, commandTimeout: 90));
    return Results.Ok(new { items, total, page, pageSize });
}).RequireAuthorization();

// SPA fallback â€“ precisa ficar DEPOIS de mapear todas as rotas /api
// Endpoint alternativo (SP) para insucessos paginados
app.MapGet("/api/relatorios/insucesso-sp", async (HttpContext ctx, IConfiguration cfg) =>
{
    var qs = ctx.Request.Query;
    var from = DateTime.TryParse(qs["from"], out var f) ? f.Date : DateTime.Today.AddDays(-30);
    var to = DateTime.TryParse(qs["to"], out var t) ? t.Date : DateTime.Today;
    var page = int.TryParse(qs["page"], out var p) ? Math.Max(1,p) : 1;
    var pageSize = int.TryParse(qs["pageSize"], out var ps) ? Math.Clamp(ps,1,500) : 50;
    int? empresaIdParam = int.TryParse(qs["empresaId"], out var id) ? id : (int?)null;

    var isAdmin = ctx.User?.IsInRole("admin") == true;
    var empresaIdClaim = GetEmpresaIdClaim(ctx.User);
    var empresaId = (!isAdmin && empresaIdClaim.HasValue) ? empresaIdClaim : empresaIdParam;

    await using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    var cmd = new CommandDefinition(
        "dbo.RelatorioInsucesso_Listar",
        new { From = from, To = to, EmpresaId = empresaId, Page = page, PageSize = pageSize },
        commandType: CommandType.StoredProcedure,
        commandTimeout: 120
    );

    using var grid = await cn.QueryMultipleAsync(cmd);
    var total = await grid.ReadFirstAsync<long>();
    var items = (await grid.ReadAsync()).ToList();
    return Results.Ok(new { items, total, page, pageSize });
}).RequireAuthorization();

app.MapPut("/api/comunicados-especiais/{registroId:long}/whatsapp", async (
    long registroId,
    WhatsAppPhoneUpdateRequest request,
    IConfiguration cfg,
    CancellationToken ct) =>
{
    if (!cfg.GetValue("WhatsApp:AllowManualSend", true))
        return Results.Forbid();

    string? normalized;
    try
    {
        normalized = NormalizeBrazilPhoneForStorage(request.Telefone);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }

    await using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    var affected = await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_Registro
   SET TelefoneWhatsapp = @TelefoneWhatsapp
     , UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;",
        new { RegistroId = registroId, TelefoneWhatsapp = normalized },
        cancellationToken: ct));

    if (affected == 0)
        return Results.NotFound(new { message = "Registro nao encontrado." });

    return Results.Ok(new { registroId, telefoneWhatsapp = normalized });
}).RequireAuthorization();

app.MapPost("/api/comunicados-especiais/{registroId:long}/whatsapp/start", async (
    long registroId,
    ComunicadoEspecialWhatsAppSendRequest request,
    IConfiguration cfg,
    IEvolutionWhatsAppService evolutionSvc,
    CancellationToken ct) =>
{
    if (!cfg.GetValue("WhatsApp:AllowManualSend", true))
        return Results.Forbid();

    await using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));

    var registro = await conn.QueryFirstOrDefaultAsync(@"
SELECT TOP 1
    RegistroId,
    Codigo,
    NomeOperadora,
    NomeEmpresa,
    Email,
    XIdMessage,
    TelefoneWhatsapp
FROM dbo.ComunicadoEspecial_Registro WITH (NOLOCK)
WHERE RegistroId = @registroId",
        new { registroId });

    if (registro is null)
        return Results.NotFound(new { message = "Registro nao encontrado." });

    string? toPhone;
    try
    {
        toPhone = NormalizeBrazilPhoneForStorage(request.Telefone) ?? NormalizeBrazilPhoneForStorage((string?)registro.TelefoneWhatsapp);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }
    if (string.IsNullOrWhiteSpace(toPhone))
        return Results.BadRequest(new { message = "Este destinatario nao possui telefone WhatsApp cadastrado." });

    var operadora = ((string?)registro.NomeOperadora)?.Trim();
    if (string.IsNullOrWhiteSpace(operadora))
        operadora = "Hapvida";

    var body = request.Body?.Trim();
    if (string.IsNullOrWhiteSpace(body))
    {
        body = $@"Ola!

A {operadora} tem um comunicado importante para voce.

Para que possamos dar continuidade e compartilhar os detalhes, por favor, responda a esta mensagem com ACEITO, autorizando o envio das informacoes.

Se nao autorizar, responda NAO ACEITO.

Ficamos no aguardo!";
    }

    EvolutionSendResult sendResult;
    try
    {
        sendResult = await evolutionSvc.SendTextAsync(toPhone, body, ct);
    }
    catch (Exception ex)
    {
        await InsertWhatsAppEventAsync(conn, "evolution_consent_error", null, false, ex.ToString(), ct);
        await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_consent_error", null, ex.ToString(), ct);
        return Results.Problem(ex.Message, statusCode: 502);
    }

    var providerMessageId = !string.IsNullOrWhiteSpace(sendResult.MessageId)
        ? sendResult.MessageId
        : $"evolution:{Guid.NewGuid():N}";

    await InsertWhatsAppMessageAsync(
        conn,
        (string?)registro.XIdMessage,
        registroId.ToString(CultureInfo.InvariantCulture),
        toPhone,
        cfg["Evolution:Instance"],
        body,
        "outbound_evolution_consent",
        providerMessageId,
        sendResult.Status,
        sendResult.RawResponse,
        ct);

    await conn.ExecuteAsync(new CommandDefinition(@"
IF EXISTS (SELECT 1 FROM dbo.ComunicadoEspecial_WhatsAppFluxo WHERE RegistroId = @RegistroId)
BEGIN
    UPDATE dbo.ComunicadoEspecial_WhatsAppFluxo
       SET TelefoneWhatsapp = @TelefoneWhatsapp,
           ConsentStatus = 'Pending',
           Step = 'consent_requested',
           LastProviderId = @ProviderMessageSid,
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
        (@RegistroId, @TelefoneWhatsapp, 'Pending', 'consent_requested', @ProviderMessageSid, SYSUTCDATETIME(), SYSUTCDATETIME());
END",
        new
        {
            RegistroId = registroId,
            TelefoneWhatsapp = toPhone,
            ProviderMessageSid = providerMessageId
        },
        cancellationToken: ct));

    await InsertWhatsAppEventAsync(conn, "evolution_consent_requested", providerMessageId, true, sendResult.RawResponse, ct);
    await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_consent_requested", providerMessageId, sendResult.RawResponse, ct);

    return Results.Ok(new
    {
        sid = providerMessageId,
        status = sendResult.Status,
        consentStatus = "Pending",
        step = "consent_requested",
        registroId
    });
}).RequireAuthorization();

app.MapPost("/api/comunicados-especiais/{registroId:long}/whatsapp/continuar", async (
    long registroId,
    IConfiguration cfg,
    IEvolutionWhatsAppService evolutionSvc,
    IAzureBlobService blobSvc,
    ICertificateComunicadoNovoService certSvc,
    CancellationToken ct) =>
{
    if (!cfg.GetValue("WhatsApp:AllowManualSend", true))
        return Results.Forbid();

    await using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));

    var flow = await conn.QueryFirstOrDefaultAsync(new CommandDefinition(@"
SELECT TOP 1
    f.RegistroId,
    f.TelefoneWhatsapp,
    f.ConsentStatus,
    f.Step,
    r.XIdMessage,
    r.Codigo,
    r.NomeOperadora,
    r.NomeEmpresa,
    r.TelefoneWhatsapp AS RegistroTelefoneWhatsapp
FROM dbo.ComunicadoEspecial_WhatsAppFluxo f WITH (NOLOCK)
JOIN dbo.ComunicadoEspecial_Registro r WITH (NOLOCK) ON r.RegistroId = f.RegistroId
WHERE f.RegistroId = @RegistroId;",
        new { RegistroId = registroId },
        cancellationToken: ct));

    if (flow is null)
        return Results.NotFound(new { message = "Fluxo WhatsApp nao encontrado para este registro." });

    var consentStatus = ((string?)flow.ConsentStatus)?.Trim();
    if (!string.Equals(consentStatus, "Accepted", StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest(new { message = "Este registro ainda nao esta marcado como ACEITO." });

    string? telefone;
    try
    {
        telefone = NormalizeBrazilPhoneForStorage((string?)flow.TelefoneWhatsapp) ?? NormalizeBrazilPhoneForStorage((string?)flow.RegistroTelefoneWhatsapp);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }

    if (string.IsNullOrWhiteSpace(telefone))
        return Results.BadRequest(new { message = "Este registro nao possui telefone WhatsApp cadastrado." });

    await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_manual_continue", null, JsonSerializer.Serialize(new { registroId, telefone }), ct);

    try
    {
        await ContinueAcceptedWhatsAppFlowAsync(conn, registroId, telefone, flow, cfg, evolutionSvc, blobSvc, certSvc, ct);
    }
    catch (Exception ex)
    {
        await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_manual_continue_error", null, ex.ToString(), ct);
        return Results.Problem(ex.Message, statusCode: 502);
    }

    return Results.Ok(new { registroId, telefone, message = "Fluxo WhatsApp continuado manualmente." });
}).RequireAuthorization();

app.MapPost("/api/comunicados-especiais/{registroId:long}/whatsapp/send", async (
    long registroId,
    ComunicadoEspecialWhatsAppSendRequest request,
    IConfiguration cfg,
    IEvolutionWhatsAppService evolutionSvc,
    CancellationToken ct) =>
{
    if (!cfg.GetValue("WhatsApp:AllowManualSend", true))
        return Results.Forbid();

    await using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));

    var registro = await conn.QueryFirstOrDefaultAsync(@"
SELECT TOP 1
    RegistroId,
    Codigo,
    NomeEmpresa,
    Email,
    Status,
    XIdMessage,
    TelefoneWhatsapp
FROM dbo.ComunicadoEspecial_Registro WITH (NOLOCK)
WHERE RegistroId = @registroId",
        new { registroId });

    if (registro is null)
        return Results.NotFound(new { message = "Registro nao encontrado." });

    string? toPhone;
    try
    {
        toPhone = NormalizeBrazilPhoneForStorage(request.Telefone) ?? NormalizeBrazilPhoneForStorage((string?)registro.TelefoneWhatsapp);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }
    if (string.IsNullOrWhiteSpace(toPhone))
        return Results.BadRequest(new { message = "Este destinatario nao possui telefone WhatsApp cadastrado." });

    var messageBody = request.Body?.Trim();
    if (string.IsNullOrWhiteSpace(messageBody))
    {
        var codigo = (string?)registro.Codigo ?? string.Empty;
        messageBody = $"Ola, identificamos que o envio do comunicado por e-mail nao foi concluido. Estamos reenviando este aviso por WhatsApp. Codigo: {codigo}.";
    }

    EvolutionSendResult sendResult;
    try
    {
        sendResult = await evolutionSvc.SendTextAsync(toPhone, messageBody, ct);
    }
    catch (Exception ex)
    {
        await InsertWhatsAppEventAsync(conn, "evolution_fallback_error", null, false, ex.ToString(), ct);
        await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_error", null, ex.ToString(), ct);
        return Results.Problem(ex.Message, statusCode: 502);
    }

    var now = DateTime.UtcNow;
    var providerMessageId = !string.IsNullOrWhiteSpace(sendResult.MessageId)
        ? sendResult.MessageId
        : $"evolution:{Guid.NewGuid():N}";

    await conn.ExecuteAsync(new CommandDefinition(@"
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
    @ToPhoneNumber,
    @FromPhoneNumber,
    @Body,
    'outbound_evolution',
    @ProviderMessageSid,
    @ProviderStatus,
    @RawResponse,
    @Now,
    @Now,
    @Now
)",
        new
        {
            EmailXIdMessage = (string?)registro.XIdMessage,
            ReferenceId = registroId.ToString(CultureInfo.InvariantCulture),
            ToPhoneNumber = toPhone,
            FromPhoneNumber = cfg["Evolution:Instance"],
            Body = messageBody,
            ProviderMessageSid = providerMessageId,
            ProviderStatus = sendResult.Status,
            RawResponse = sendResult.RawResponse,
            Now = now
        },
        cancellationToken: ct));

    await InsertWhatsAppEventAsync(conn, "evolution_fallback_send", providerMessageId, true, sendResult.RawResponse, ct);
    await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_sent", providerMessageId, sendResult.RawResponse, ct);

    return Results.Ok(new
    {
        sid = providerMessageId,
        status = sendResult.Status,
        registroId
    });
}).RequireAuthorization();

app.MapPost("/api/evolution/whatsapp/webhook", async (
    HttpRequest request,
    IConfiguration cfg,
    IEvolutionWhatsAppService evolutionSvc,
    IAzureBlobService blobSvc,
    ICertificateComunicadoNovoService certSvc,
    CancellationToken ct) =>
{
    using var reader = new StreamReader(request.Body, Encoding.UTF8);
    var raw = await reader.ReadToEndAsync(ct);
    var now = DateTime.UtcNow;

    string? eventName = null;
    string? providerMessageId = null;
    string? providerStatus = null;
    string? from = null;
    string? to = null;
    string? body = null;
    bool inbound = false;

    try
    {
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        eventName = TryGetString(root, "event") ?? TryGetString(root, "eventName");

        if (root.TryGetProperty("data", out var data))
        {
            var item = data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0 ? data[0] : data;
            providerMessageId = TryReadEvolutionMessageId(item);
            providerStatus = TryReadEvolutionStatus(item, eventName);
            var pollSelection = TryReadEvolutionPollSelection(item);

            if (item.TryGetProperty("key", out var key))
            {
                from = TryGetString(key, "remoteJid");
                to = TryGetString(key, "participant");
                inbound = key.TryGetProperty("fromMe", out var fromMe) &&
                    fromMe.ValueKind == JsonValueKind.False;
            }
            else
            {
                from = TryGetString(item, "remoteJid");
                to = TryGetString(item, "participant");
            }

            if (!string.IsNullOrWhiteSpace(pollSelection))
                inbound = true;

            body = pollSelection ?? TryReadEvolutionInboundText(item) ?? TryGetString(item, "messageType") ?? TryGetString(item, "pushName");
        }
    }
    catch
    {
        eventName = "parse_error";
    }

    await using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    await InsertWhatsAppEventAsync(conn, "evolution_" + (eventName ?? "webhook"), providerMessageId, true, raw, ct);

    if (!string.IsNullOrWhiteSpace(providerMessageId))
    {
        await conn.ExecuteAsync(new CommandDefinition(@"
IF EXISTS (SELECT 1 FROM dbo.WhatsAppMessage WHERE ProviderMessageSid = @ProviderMessageSid)
BEGIN
    UPDATE dbo.WhatsAppMessage
       SET ProviderStatus = COALESCE(@ProviderStatus, ProviderStatus),
           StatusCallbackRaw = @RawPayload,
           UpdatedAtUtc = @Now,
           SentAtUtc = CASE WHEN @ProviderStatus IN ('sent', 'server_ack') AND SentAtUtc IS NULL THEN @Now ELSE SentAtUtc END,
           DeliveredAtUtc = CASE WHEN @ProviderStatus IN ('delivered', 'delivery_ack') AND DeliveredAtUtc IS NULL THEN @Now ELSE DeliveredAtUtc END,
           ReadAtUtc = CASE WHEN @ProviderStatus IN ('read', 'read_ack', 'played') AND ReadAtUtc IS NULL THEN @Now ELSE ReadAtUtc END,
           FailedAtUtc = CASE WHEN @ProviderStatus IN ('failed', 'error') AND FailedAtUtc IS NULL THEN @Now ELSE FailedAtUtc END
     WHERE ProviderMessageSid = @ProviderMessageSid;
END
ELSE
BEGIN
    INSERT INTO dbo.WhatsAppMessage
    (
        ToPhoneNumber,
        FromPhoneNumber,
        Body,
        Direction,
        ProviderMessageSid,
        ProviderStatus,
        StatusCallbackRaw,
        CreatedAtUtc,
        UpdatedAtUtc
    )
    VALUES
    (
        @ToPhoneNumber,
        @FromPhoneNumber,
        @Body,
        'evolution_webhook',
        @ProviderMessageSid,
        @ProviderStatus,
        @RawPayload,
        @Now,
        @Now
    );
END",
            new
            {
                ProviderMessageSid = providerMessageId,
                ProviderStatus = providerStatus,
                RawPayload = raw,
                ToPhoneNumber = NormalizePhone(to),
                FromPhoneNumber = NormalizePhone(from),
                Body = body,
                Now = now
            },
            cancellationToken: ct));

        if (inbound && !string.IsNullOrWhiteSpace(body))
        {
            try
            {
                var inboundPhone = NormalizeBrazilPhoneForStorage(from);
                if (!string.IsNullOrWhiteSpace(inboundPhone))
                {
                    await HandleComunicadoEspecialWhatsAppInboundAsync(
                        conn,
                        inboundPhone,
                        body,
                        providerMessageId,
                        raw,
                        cfg,
                        evolutionSvc,
                        blobSvc,
                        certSvc,
                        ct);
                }
            }
            catch (Exception ex)
            {
                await InsertWhatsAppEventAsync(
                    conn,
                    "evolution_inbound_flow_error",
                    providerMessageId,
                    false,
                    JsonSerializer.Serialize(new { error = ex.Message, stack = ex.ToString(), raw }),
                    ct);
            }
        }

        var referenceId = await conn.QueryFirstOrDefaultAsync<string?>(new CommandDefinition(@"
SELECT TOP 1 ReferenceId
FROM dbo.WhatsAppMessage WITH (NOLOCK)
WHERE ProviderMessageSid = @ProviderMessageSid;",
            new { ProviderMessageSid = providerMessageId },
            cancellationToken: ct));

        if (long.TryParse(referenceId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var registroId))
        {
            await InsertComunicadoEspecialEventAsync(
                conn,
                registroId,
                "whatsapp_" + (providerStatus ?? eventName ?? "webhook"),
                providerMessageId,
                raw,
                ct);
        }
    }

    return Results.Ok(new { received = true });
}).AllowAnonymous();

// Comunicados Especiais: busca por lote/arquivo, nome da empresa ou email
app.MapGet("/api/comunicados-especiais", async (HttpContext ctx, IConfiguration cfg) =>
{
    var q = (ctx.Request.Query["q"].ToString() ?? "").Trim();
    var whatsapp = (ctx.Request.Query["whatsapp"].ToString() ?? "all").Trim().ToLowerInvariant();
    if (q.Length < 2 && whatsapp == "all")
        return Results.BadRequest("Informe ao menos 2 caracteres ou selecione um filtro WhatsApp.");
    var motivo = (ctx.Request.Query["motivo"].ToString() ?? "all").Trim().ToLowerInvariant();

    var page = int.TryParse(ctx.Request.Query["page"], out var p) && p > 0 ? p : 1;
    var pageSize = int.TryParse(ctx.Request.Query["pageSize"], out var ps) && ps > 0 ? Math.Min(ps, 500) : 50;
    var offset = (page - 1) * pageSize;

    using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));

    var isNumeric = long.TryParse(q, out var loteId);
    var isEmail = q.Contains("@");
    var qDigits = new string(q.Where(char.IsDigit).ToArray());
    if (qDigits.Length == 0)
        qDigits = "NO_DIGITS";
    var motivoFilter = motivo switch
    {
        "imotivada" => " AND LTRIM(RTRIM(ISNULL(r.Cnpj, ''))) <> '00000000000000' ",
        "inadimplencia" => " AND LTRIM(RTRIM(ISNULL(r.Cnpj, ''))) = '00000000000000' ",
        _ => ""
    };
    var whatsappFilter = whatsapp switch
    {
        "with" => " AND (f.RegistroId IS NOT NULL OR EXISTS (SELECT 1 FROM dbo.WhatsAppMessage wx WITH (NOLOCK) WHERE wx.ReferenceId = CONVERT(NVARCHAR(30), r.RegistroId) OR (r.XIdMessage IS NOT NULL AND wx.EmailXIdMessage = r.XIdMessage))) ",
        "pending" => " AND (LOWER(LTRIM(RTRIM(ISNULL(f.ConsentStatus, '')))) = 'pending' OR LOWER(LTRIM(RTRIM(ISNULL(f.Step, '')))) IN ('consent_requested', 'started')) ",
        "accepted" => " AND LOWER(LTRIM(RTRIM(ISNULL(f.ConsentStatus, '')))) = 'accepted' ",
        "rejected" => " AND LOWER(LTRIM(RTRIM(ISNULL(f.ConsentStatus, '')))) IN ('rejected', 'not_accepted', 'nao_aceito', 'nao aceito') ",
        "error" => " AND (EXISTS (SELECT 1 FROM dbo.ComunicadoEspecial_Evento ev WITH (NOLOCK) WHERE ev.RegistroId = r.RegistroId AND ev.EventType LIKE 'whatsapp%error%') OR EXISTS (SELECT 1 FROM dbo.WhatsAppMessage wx WITH (NOLOCK) WHERE (wx.ReferenceId = CONVERT(NVARCHAR(30), r.RegistroId) OR (r.XIdMessage IS NOT NULL AND wx.EmailXIdMessage = r.XIdMessage)) AND NULLIF(LTRIM(RTRIM(wx.ErrorMessage)), '') IS NOT NULL)) ",
        _ => ""
    };

    string sqlCount;
    string sqlPage;
    object param;


    if (q.Length < 2 && whatsapp != "all")
    {
        sqlCount = @"
            SELECT COUNT_BIG(*)
            FROM dbo.ComunicadoEspecial_Registro r WITH (NOLOCK)
            LEFT JOIN dbo.ComunicadoEspecial_WhatsAppFluxo f WITH (NOLOCK) ON f.RegistroId = r.RegistroId
            WHERE 1=1" + motivoFilter + whatsappFilter + @";";

        sqlPage = @"
            SELECT
                r.RegistroId,
                r.LoteId,
                r.Lote,
                l.FileName,
                l.ImportedAt,
                r.Codigo,
                r.NomeOperadora,
                r.NomeEmpresa,
                r.Cnpj,
                r.DataRef,
                r.Email,
                r.Status,
                r.SentAt,
                r.LastEventAt,
                r.XIdMessage,
                r.TelefoneWhatsapp,
                wm.ProviderStatus AS WhatsAppStatus,
                wm.UpdatedAtUtc AS WhatsAppUpdatedAtUtc,
                wm.ErrorMessage AS WhatsAppErro,
                f.ConsentStatus AS WhatsAppConsentStatus,
                f.Step AS WhatsAppStep,
                f.LastInboundText AS WhatsAppLastInboundText,
                f.AcceptedAt AS WhatsAppAcceptedAt,
                f.RejectedAt AS WhatsAppRejectedAt
            FROM dbo.ComunicadoEspecial_Registro r WITH (NOLOCK)
            JOIN dbo.ComunicadoEspecial_Lote l WITH (NOLOCK) ON l.LoteId = r.LoteId
            LEFT JOIN dbo.ComunicadoEspecial_WhatsAppFluxo f WITH (NOLOCK) ON f.RegistroId = r.RegistroId
            OUTER APPLY (
                SELECT TOP 1 ProviderStatus, UpdatedAtUtc, ErrorMessage
                FROM dbo.WhatsAppMessage WITH (NOLOCK)
                WHERE ReferenceId = CONVERT(NVARCHAR(30), r.RegistroId)
                   OR (r.XIdMessage IS NOT NULL AND EmailXIdMessage = r.XIdMessage)
                ORDER BY CreatedAtUtc DESC, WhatsAppMessageId DESC
            ) wm
            WHERE 1=1
            " + motivoFilter + whatsappFilter + @"
            ORDER BY r.RegistroId DESC
            OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY;";

        param = new { q, qDigits, offset, pageSize };
    }
    else if (isNumeric)
    {
        sqlCount = @"
            SELECT COUNT_BIG(*)
            FROM dbo.ComunicadoEspecial_Registro r WITH (NOLOCK)
            LEFT JOIN dbo.ComunicadoEspecial_WhatsAppFluxo f WITH (NOLOCK) ON f.RegistroId = r.RegistroId
            WHERE (r.LoteId = @loteId
               OR r.Lote = @q
               OR r.Codigo LIKE N'%' + @q + N'%'
               OR r.Cnpj LIKE N'%' + @qDigits + N'%'
               OR r.TelefoneWhatsapp LIKE N'%' + @qDigits + N'%')" + motivoFilter + whatsappFilter + @";";

        sqlPage = @"
            SELECT
                r.RegistroId,
                r.LoteId,
                r.Lote,
                l.FileName,
                l.ImportedAt,
                r.Codigo,
                r.NomeOperadora,
                r.NomeEmpresa,
                r.Cnpj,
                r.DataRef,
                r.Email,
                r.Status,
                r.SentAt,
                r.LastEventAt,
                r.XIdMessage,
                r.TelefoneWhatsapp,
                wm.ProviderStatus AS WhatsAppStatus,
                wm.UpdatedAtUtc AS WhatsAppUpdatedAtUtc,
                wm.ErrorMessage AS WhatsAppErro,
                f.ConsentStatus AS WhatsAppConsentStatus,
                f.Step AS WhatsAppStep,
                f.LastInboundText AS WhatsAppLastInboundText,
                f.AcceptedAt AS WhatsAppAcceptedAt,
                f.RejectedAt AS WhatsAppRejectedAt
            FROM dbo.ComunicadoEspecial_Registro r WITH (NOLOCK)
            JOIN dbo.ComunicadoEspecial_Lote l WITH (NOLOCK) ON l.LoteId = r.LoteId
            LEFT JOIN dbo.ComunicadoEspecial_WhatsAppFluxo f WITH (NOLOCK) ON f.RegistroId = r.RegistroId
            OUTER APPLY (
                SELECT TOP 1 ProviderStatus, UpdatedAtUtc, ErrorMessage
                FROM dbo.WhatsAppMessage WITH (NOLOCK)
                WHERE ReferenceId = CONVERT(NVARCHAR(30), r.RegistroId)
                   OR (r.XIdMessage IS NOT NULL AND EmailXIdMessage = r.XIdMessage)
                ORDER BY CreatedAtUtc DESC, WhatsAppMessageId DESC
            ) wm
            WHERE (r.LoteId = @loteId
               OR r.Lote = @q
               OR r.Codigo LIKE N'%' + @q + N'%'
               OR r.Cnpj LIKE N'%' + @qDigits + N'%'
               OR r.TelefoneWhatsapp LIKE N'%' + @qDigits + N'%')
            " + motivoFilter + whatsappFilter + @"
            ORDER BY r.RegistroId DESC
            OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY;";

        param = new { q, qDigits, loteId, offset, pageSize };
    }
    else if (isEmail)
    {
        sqlCount = @"
            SELECT COUNT_BIG(*)
            FROM dbo.ComunicadoEspecial_Registro r WITH (NOLOCK)
            LEFT JOIN dbo.ComunicadoEspecial_WhatsAppFluxo f WITH (NOLOCK) ON f.RegistroId = r.RegistroId
            WHERE (r.Email LIKE N'%' + @q + N'%'
               OR r.Codigo LIKE N'%' + @q + N'%')" + motivoFilter + whatsappFilter + @";";

        sqlPage = @"
            SELECT
                r.RegistroId,
                r.LoteId,
                r.Lote,
                l.FileName,
                l.ImportedAt,
                r.Codigo,
                r.NomeOperadora,
                r.NomeEmpresa,
                r.Cnpj,
                r.DataRef,
                r.Email,
                r.Status,
                r.SentAt,
                r.LastEventAt,
                r.XIdMessage,
                r.TelefoneWhatsapp,
                wm.ProviderStatus AS WhatsAppStatus,
                wm.UpdatedAtUtc AS WhatsAppUpdatedAtUtc,
                wm.ErrorMessage AS WhatsAppErro,
                f.ConsentStatus AS WhatsAppConsentStatus,
                f.Step AS WhatsAppStep,
                f.LastInboundText AS WhatsAppLastInboundText,
                f.AcceptedAt AS WhatsAppAcceptedAt,
                f.RejectedAt AS WhatsAppRejectedAt
            FROM dbo.ComunicadoEspecial_Registro r WITH (NOLOCK)
            JOIN dbo.ComunicadoEspecial_Lote l WITH (NOLOCK) ON l.LoteId = r.LoteId
            LEFT JOIN dbo.ComunicadoEspecial_WhatsAppFluxo f WITH (NOLOCK) ON f.RegistroId = r.RegistroId
            OUTER APPLY (
                SELECT TOP 1 ProviderStatus, UpdatedAtUtc, ErrorMessage
                FROM dbo.WhatsAppMessage WITH (NOLOCK)
                WHERE ReferenceId = CONVERT(NVARCHAR(30), r.RegistroId)
                   OR (r.XIdMessage IS NOT NULL AND EmailXIdMessage = r.XIdMessage)
                ORDER BY CreatedAtUtc DESC, WhatsAppMessageId DESC
            ) wm
            WHERE (r.Email LIKE N'%' + @q + N'%'
               OR r.Codigo LIKE N'%' + @q + N'%')
            " + motivoFilter + whatsappFilter + @"
            ORDER BY r.RegistroId DESC
            OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY;";

        param = new { q, qDigits, offset, pageSize };
    }
    else
    {
        sqlCount = @"
            SELECT COUNT_BIG(*)
            FROM dbo.ComunicadoEspecial_Registro r WITH (NOLOCK)
            LEFT JOIN dbo.ComunicadoEspecial_WhatsAppFluxo f WITH (NOLOCK) ON f.RegistroId = r.RegistroId
            WHERE (
                    r.Lote LIKE N'%' + @q + N'%'
                    OR
                    r.NomeEmpresa LIKE N'%' + @q + N'%'
                    OR r.Email LIKE N'%' + @q + N'%'
                    OR r.Codigo LIKE N'%' + @q + N'%'
                    OR r.Cnpj LIKE N'%' + @qDigits + N'%'
                    OR r.TelefoneWhatsapp LIKE N'%' + @qDigits + N'%'
                    OR r.LoteId IN (
                    SELECT l.LoteId
                    FROM dbo.ComunicadoEspecial_Lote l WITH (NOLOCK)
                    WHERE l.FileName LIKE N'%' + @q + N'%'
                    )
                  )" + motivoFilter + whatsappFilter + @";";

        sqlPage = @"
            SELECT
                r.RegistroId,
                r.LoteId,
                r.Lote,
                l.FileName,
                l.ImportedAt,
                r.Codigo,
                r.NomeOperadora,
                r.NomeEmpresa,
                r.Cnpj,
                r.DataRef,
                r.Email,
                r.Status,
                r.SentAt,
                r.LastEventAt,
                r.XIdMessage,
                r.TelefoneWhatsapp,
                wm.ProviderStatus AS WhatsAppStatus,
                wm.UpdatedAtUtc AS WhatsAppUpdatedAtUtc,
                wm.ErrorMessage AS WhatsAppErro,
                f.ConsentStatus AS WhatsAppConsentStatus,
                f.Step AS WhatsAppStep,
                f.LastInboundText AS WhatsAppLastInboundText,
                f.AcceptedAt AS WhatsAppAcceptedAt,
                f.RejectedAt AS WhatsAppRejectedAt
            FROM dbo.ComunicadoEspecial_Registro r WITH (NOLOCK)
            JOIN dbo.ComunicadoEspecial_Lote l WITH (NOLOCK) ON l.LoteId = r.LoteId
            LEFT JOIN dbo.ComunicadoEspecial_WhatsAppFluxo f WITH (NOLOCK) ON f.RegistroId = r.RegistroId
            OUTER APPLY (
                SELECT TOP 1 ProviderStatus, UpdatedAtUtc, ErrorMessage
                FROM dbo.WhatsAppMessage WITH (NOLOCK)
                WHERE ReferenceId = CONVERT(NVARCHAR(30), r.RegistroId)
                   OR (r.XIdMessage IS NOT NULL AND EmailXIdMessage = r.XIdMessage)
                ORDER BY CreatedAtUtc DESC, WhatsAppMessageId DESC
            ) wm
            WHERE (
                    r.Lote LIKE N'%' + @q + N'%'
                    OR
                    r.NomeEmpresa LIKE N'%' + @q + N'%'
                    OR r.Email LIKE N'%' + @q + N'%'
                    OR r.Codigo LIKE N'%' + @q + N'%'
                    OR r.Cnpj LIKE N'%' + @qDigits + N'%'
                    OR r.TelefoneWhatsapp LIKE N'%' + @qDigits + N'%'
                    OR r.LoteId IN (
                    SELECT l2.LoteId
                    FROM dbo.ComunicadoEspecial_Lote l2 WITH (NOLOCK)
                    WHERE l2.FileName LIKE N'%' + @q + N'%'
                    )
                  )
            " + motivoFilter + whatsappFilter + @"
            ORDER BY r.RegistroId DESC
            OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY;";

        param = new { q, qDigits, offset, pageSize };
    }

    var total = await conn.ExecuteScalarAsync<long>(sqlCount, param);
    var items = await conn.QueryAsync(sqlPage, param);

    return Results.Ok(new { items, total, page, pageSize });
}).RequireAuthorization();

app.MapGet("/api/comunicados-especiais/dashboard", async (HttpContext ctx, IConfiguration cfg) =>
{
    var qs = ctx.Request.Query;
    var q = (qs["q"].ToString() ?? "").Trim();
    var motivo = (qs["motivo"].ToString() ?? "all").Trim().ToLowerInvariant();

    using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));

    var where = new System.Text.StringBuilder("WHERE 1=1");
    object param;

    if (!string.IsNullOrWhiteSpace(q))
    {
        var isNumeric = long.TryParse(q, out var loteId);
        var isEmail = q.Contains("@");
        var qDigits = new string(q.Where(char.IsDigit).ToArray());
        if (qDigits.Length == 0)
            qDigits = "NO_DIGITS";
        if (isNumeric)
        {
            where.Append(" AND (r.LoteId = @loteId OR r.Lote = @q OR r.Codigo LIKE N'%' + @q + N'%' OR r.Cnpj LIKE N'%' + @qDigits + N'%' OR r.TelefoneWhatsapp LIKE N'%' + @qDigits + N'%')");
            param = new { q, qDigits, loteId };
        }
        else if (isEmail)
        {
            where.Append(" AND (r.Email LIKE N'%' + @q + N'%' OR r.Codigo LIKE N'%' + @q + N'%')");
            param = new { q };
        }
        else
        {
            where.Append(@"
                AND (
                    r.Lote LIKE N'%' + @q + N'%'
                    OR
                    r.NomeEmpresa LIKE N'%' + @q + N'%'
                    OR r.Email LIKE N'%' + @q + N'%'
                    OR r.Codigo LIKE N'%' + @q + N'%'
                    OR r.Cnpj LIKE N'%' + @qDigits + N'%'
                    OR r.TelefoneWhatsapp LIKE N'%' + @qDigits + N'%'
                    OR l.FileName LIKE N'%' + @q + N'%'
                )");
            param = new { q, qDigits };
        }
    }
    else
    {
        param = new { q };
    }

    if (motivo == "imotivada")
    {
        where.Append(" AND LTRIM(RTRIM(ISNULL(r.Cnpj, ''))) <> '00000000000000'");
    }
    else if (motivo == "inadimplencia")
    {
        where.Append(" AND LTRIM(RTRIM(ISNULL(r.Cnpj, ''))) = '00000000000000'");
    }

    var sql = $@"
        SELECT
            COUNT_BIG(*) AS EnviadoGlobal,
            SUM(CASE WHEN LOWER(LTRIM(RTRIM(ISNULL(r.Status, '')))) IN ('delivery','delivered','entregue','open','aberto','click','clique') THEN 1 ELSE 0 END) AS EmailEntregue,
            SUM(CASE WHEN LOWER(LTRIM(RTRIM(ISNULL(r.Status, '')))) IN ('open','aberto','click','clique') THEN 1 ELSE 0 END) AS EmailEntregueAberto,
            COUNT(DISTINCT r.LoteId) AS TotalLotes,
            SUM(CASE WHEN LTRIM(RTRIM(ISNULL(r.Cnpj, ''))) <> '00000000000000' THEN 1 ELSE 0 END) AS TotalImotivada,
            SUM(CASE WHEN LTRIM(RTRIM(ISNULL(r.Cnpj, ''))) = '00000000000000' THEN 1 ELSE 0 END) AS TotalInadimplencia
        FROM dbo.ComunicadoEspecial_Registro r WITH (NOLOCK)
        JOIN dbo.ComunicadoEspecial_Lote l WITH (NOLOCK) ON l.LoteId = r.LoteId
        {where};";

    var data = await conn.QueryFirstOrDefaultAsync(sql, param);
    return Results.Ok(new
    {
        enviadoGlobal = (long?)data?.EnviadoGlobal ?? 0,
        emailEntregue = (long?)data?.EmailEntregue ?? 0,
        emailEntregueAberto = (long?)data?.EmailEntregueAberto ?? 0,
        totalLotes = (long?)data?.TotalLotes ?? 0,
        totalImotivada = (long?)data?.TotalImotivada ?? 0,
        totalInadimplencia = (long?)data?.TotalInadimplencia ?? 0
    });
}).RequireAuthorization();

app.MapGet("/api/comunicados-especiais/export", async (HttpContext ctx, IConfiguration cfg) =>
{
    var qs = ctx.Request.Query;
    var q = (qs["q"].ToString() ?? "").Trim();
    var motivo = (qs["motivo"].ToString() ?? "all").Trim().ToLowerInvariant();

    using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));

    var where = new System.Text.StringBuilder("WHERE 1=1");
    object param;

    if (!string.IsNullOrWhiteSpace(q))
    {
        var isNumeric = long.TryParse(q, out var loteId);
        var isEmail = q.Contains("@");
        if (isNumeric)
        {
            where.Append(" AND (r.LoteId = @loteId OR r.Lote = @q)");
            param = new { q, loteId };
        }
        else if (isEmail)
        {
            where.Append(" AND r.Email LIKE N'%' + @q + N'%'");
            param = new { q };
        }
        else
        {
            where.Append(@"
                AND (
                    r.Lote LIKE N'%' + @q + N'%'
                    OR
                    r.NomeEmpresa LIKE N'%' + @q + N'%'
                    OR l.FileName LIKE N'%' + @q + N'%'
                )");
            param = new { q };
        }
    }
    else
    {
        param = new { q };
    }

    if (motivo == "imotivada")
    {
        where.Append(" AND LTRIM(RTRIM(ISNULL(r.Cnpj, ''))) <> '00000000000000'");
    }
    else if (motivo == "inadimplencia")
    {
        where.Append(" AND LTRIM(RTRIM(ISNULL(r.Cnpj, ''))) = '00000000000000'");
    }

    var sql = $@"
        SELECT
            r.LoteId,
            r.Lote,
            l.FileName,
            l.ImportedAt,
            r.Codigo,
            r.NomeOperadora,
            r.NomeEmpresa,
            r.Cnpj,
            r.DataRef,
            r.Email,
            r.Status,
            r.SentAt,
            r.LastEventAt,
            r.XIdMessage,
            CASE
                WHEN LTRIM(RTRIM(ISNULL(r.Cnpj, ''))) = '00000000000000' THEN N'Inadimplencia'
                ELSE N'Rescisao imotivada'
            END AS TipoMotivo
        FROM dbo.ComunicadoEspecial_Registro r WITH (NOLOCK)
        JOIN dbo.ComunicadoEspecial_Lote l WITH (NOLOCK) ON l.LoteId = r.LoteId
        {where}
        ORDER BY r.SentAt DESC, r.RegistroId DESC;";

    var rows = (await conn.QueryAsync(sql, param)).ToList();

    static string Csv(object? value)
    {
        var s = (value ?? "").ToString() ?? "";
        s = s.Replace(";", " ").Replace("\r", " ").Replace("\n", " ").Trim();
        return s;
    }

    static string FmtDate(object? value, bool dateOnly = false)
    {
        if (value is null) return "";
        if (value is DateTime dt)
            return dateOnly ? dt.ToString("yyyy-MM-dd") : dt.ToString("yyyy-MM-dd HH:mm:ss");
        if (DateTime.TryParse(value.ToString(), out var parsed))
            return dateOnly ? parsed.ToString("yyyy-MM-dd") : parsed.ToString("yyyy-MM-dd HH:mm:ss");
        return "";
    }

    static string HtmlCell(object? value)
    {
        return System.Net.WebUtility.HtmlEncode((value ?? "").ToString() ?? "");
    }

    var sb = new System.Text.StringBuilder();
    sb.AppendLine("<html><head><meta charset=\"utf-8\" /></head><body>");
    sb.AppendLine("<table border=\"1\">");
    sb.AppendLine("<tr><th>LoteId</th><th>Lote</th><th>Arquivo</th><th>ImportedAt</th><th>Codigo</th><th>Operadora</th><th>Empresa</th><th>Cnpj</th><th>DataRef</th><th>Email</th><th>Status</th><th>SentAt</th><th>LastEventAt</th><th>XIdMessage</th><th>TipoMotivo</th></tr>");
    foreach (var r in rows)
    {
        sb.AppendLine("<tr>");
        sb.AppendLine($"<td>{HtmlCell(Csv(r.LoteId))}</td>");
        sb.AppendLine($"<td>{HtmlCell(Csv(r.Lote))}</td>");
        sb.AppendLine($"<td>{HtmlCell(Csv(r.FileName))}</td>");
        sb.AppendLine($"<td>{HtmlCell(Csv(FmtDate(r.ImportedAt)))}</td>");
        sb.AppendLine($"<td>{HtmlCell(Csv(r.Codigo))}</td>");
        sb.AppendLine($"<td>{HtmlCell(Csv(r.NomeOperadora))}</td>");
        sb.AppendLine($"<td>{HtmlCell(Csv(r.NomeEmpresa))}</td>");
        sb.AppendLine($"<td>{HtmlCell(Csv(r.Cnpj))}</td>");
        sb.AppendLine($"<td>{HtmlCell(Csv(FmtDate(r.DataRef, dateOnly: true)))}</td>");
        sb.AppendLine($"<td>{HtmlCell(Csv(r.Email))}</td>");
        sb.AppendLine($"<td>{HtmlCell(Csv(r.Status))}</td>");
        sb.AppendLine($"<td>{HtmlCell(Csv(FmtDate(r.SentAt)))}</td>");
        sb.AppendLine($"<td>{HtmlCell(Csv(FmtDate(r.LastEventAt)))}</td>");
        sb.AppendLine($"<td>{HtmlCell(Csv(r.XIdMessage))}</td>");
        sb.AppendLine($"<td>{HtmlCell(Csv(r.TipoMotivo))}</td>");
        sb.AppendLine("</tr>");
    }
    sb.AppendLine("</table>");
    sb.AppendLine("</body></html>");

    var bytes = System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
    return Results.File(bytes, "application/vnd.ms-excel; charset=utf-8", $"comunicados_especiais_{DateTime.UtcNow:yyyyMMddHHmmss}.xls");
}).RequireAuthorization();

// Certificado por arquivo JSON (Comunicados Especiais)
// Ex.: file=3ad27c4387b541b1b2bf6c5e21886908.json OU file=3ad27c...
app.MapGet("/api/comunicados-especiais/certificado", async (
    string file,
    HttpContext ctx,
    IConfiguration cfg,
    IWebHostEnvironment env,
    IAzureBlobService blobSvc,
    ICertificateComunicadoNovoService certSvc,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(file)) return Results.BadRequest(new { message = "file_invalido" });

    var candidates = BuildCandidates(file);
    var baseName = System.IO.Path.GetFileNameWithoutExtension(candidates[0]);
    Stream? s = null;
    foreach (var n in candidates)
    {
        s = await blobSvc.TryDownloadAsync(n, ct);
        if (s != null) break;
    }
    if (s is null) return Results.NotFound(new { message = "Arquivo JSON nÃ£o encontrado no storage." });

    var pdf = await certSvc.TryGenerateAsync(s, ct);
    if (pdf is null) return Results.Problem("Falha ao gerar PDF do certificado.", statusCode: 500);
    CopyMainCertificateDebugText(env, baseName);

    await using (var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection")))
    {
        var evidenceRow = await cn.QueryFirstOrDefaultAsync(new CommandDefinition(@"
SELECT TOP 1
    r.RegistroId,
    r.Codigo,
    r.NomeOperadora,
    r.NomeEmpresa,
    r.Email,
    r.TelefoneWhatsapp,
    f.TelefoneWhatsapp AS FluxoTelefoneWhatsapp,
    f.ConsentStatus,
    f.Step,
    f.LastInboundText,
    f.LastProviderId,
    f.AcceptedAt,
    f.UpdatedAt,
    consent.EventAt AS ConsentRequestedAt,
    consent.ProviderId AS ConsentProviderId,
    inbound.EventAt AS InboundAt,
    inbound.ProviderId AS InboundProviderId,
    privacy.EventAt AS PrivacySentAt,
    privacy.ProviderId AS PrivacyProviderId,
    details.EventAt AS DetailsSentAt,
    details.ProviderId AS DetailsProviderId,
    letter.EventAt AS LetterSentAt,
    letter.ProviderId AS LetterProviderId
FROM dbo.ComunicadoEspecial_Registro r WITH (NOLOCK)
JOIN dbo.ComunicadoEspecial_WhatsAppFluxo f WITH (NOLOCK) ON f.RegistroId = r.RegistroId
OUTER APPLY (
    SELECT TOP 1 EventAt, ProviderId
    FROM dbo.ComunicadoEspecial_Evento WITH (NOLOCK)
    WHERE RegistroId = r.RegistroId AND EventType = 'whatsapp_consent_requested'
    ORDER BY EventAt DESC, EventoId DESC
) consent
OUTER APPLY (
    SELECT TOP 1 EventAt, ProviderId
    FROM dbo.ComunicadoEspecial_Evento WITH (NOLOCK)
    WHERE RegistroId = r.RegistroId AND EventType = 'whatsapp_inbound'
    ORDER BY EventAt DESC, EventoId DESC
) inbound
OUTER APPLY (
    SELECT TOP 1 EventAt, ProviderId
    FROM dbo.ComunicadoEspecial_Evento WITH (NOLOCK)
    WHERE RegistroId = r.RegistroId AND EventType = 'whatsapp_privacy_sent'
    ORDER BY EventAt DESC, EventoId DESC
) privacy
OUTER APPLY (
    SELECT TOP 1 EventAt, ProviderId
    FROM dbo.ComunicadoEspecial_Evento WITH (NOLOCK)
    WHERE RegistroId = r.RegistroId AND EventType = 'whatsapp_details_sent'
    ORDER BY EventAt DESC, EventoId DESC
) details
OUTER APPLY (
    SELECT TOP 1 EventAt, ProviderId
    FROM dbo.ComunicadoEspecial_Evento WITH (NOLOCK)
    WHERE RegistroId = r.RegistroId AND EventType = 'whatsapp_letter_sent'
    ORDER BY EventAt DESC, EventoId DESC
) letter
WHERE r.Codigo = @Codigo
  AND f.ConsentStatus = 'Accepted';",
            new { Codigo = baseName },
            cancellationToken: ct));
        LogWhatsAppCertificateEvidence("query", baseName, evidenceRow, null);
        var evidence = MapWhatsAppCertificateEvidence(evidenceRow);
        LogWhatsAppCertificateEvidence("mapped", baseName, evidenceRow, evidence);

        if (evidence is not null)
        {
            WriteWhatsAppCertificatePageDebugText(baseName, evidence);
            var evidencePdf = BuildWhatsAppCertificateEvidencePdf(evidence);
            LogWhatsAppCertificateEvidence("pdf-built", baseName, evidenceRow, evidence, $"evidencePdfBytes={evidencePdf.Length}");
            pdf = TryInsertPdfBytesBeforeLastPage(pdf, evidencePdf);
            LogWhatsAppCertificateEvidence("pdf-inserted", baseName, evidenceRow, evidence, $"finalPdfBytes={pdf.Length}");
        }
        else
        {
            LogWhatsAppCertificateEvidence("not-inserted", baseName, evidenceRow, null, "evidence_null");
        }
    }

    var fileName = $"{baseName}_{DateTime.UtcNow:yyyyMMddHHmmss}.pdf";
    ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{fileName}\"";
    return Results.File(pdf, "application/pdf", fileName);

    static List<string> BuildCandidates(string raw)
    {
        var s = (raw ?? string.Empty).Trim();
        if (s.StartsWith("/", StringComparison.Ordinal))
            s = s.TrimStart('/');

        var hasComunicadosPrefix = s.StartsWith("COMUNICADOS/", StringComparison.OrdinalIgnoreCase);
        string InComunicados(string name) => hasComunicadosPrefix ? name : $"COMUNICADOS/{name}";

        var list = new List<string>();
        if (s.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(InComunicados(s));
            if (!s.EndsWith(".json", StringComparison.Ordinal))
            {
                list.Add(InComunicados(s.Substring(0, s.Length - 5) + ".json"));
            }
        }
        else
        {
            list.Add(InComunicados(s + ".json"));
            list.Add(InComunicados(s + ".Json"));
            list.Add(InComunicados(s + ".JSON"));
        }
        return list.Distinct(StringComparer.Ordinal).ToList();
    }
}).RequireAuthorization();


// Auth: fluxo de recuperaÃ§Ã£o e troca de senha
app.MapPost("/api/auth/forgot", async (ForgotPasswordRequest? request, IConfiguration cfg) =>
{
    if (request?.Email is null || string.IsNullOrWhiteSpace(request.Email))
        return Results.BadRequest("Email invÃ¡lido.");

    var normalizedEmail = request.Email.Trim();
    await using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    var row = await conn.QueryFirstOrDefaultAsync(
        "SELECT Senha_Id FROM Senha WHERE LTRIM(RTRIM(Senha_email)) = @Email AND Senha_Status = 1",
        new { Email = normalizedEmail });

    if (row is null) return Results.Ok(); // nÃ£o revela existÃªncia

    var code = new Random().Next(100000, 999999);
    await conn.ExecuteAsync(
        "UPDATE Senha SET Senha_Codigo = @code WHERE Senha_Id = @id",
        new { code, id = (int)row.Senha_Id });

    try
    {
        var sgKey = cfg["SendGrid:ApiKey"] ?? Environment.GetEnvironmentVariable("SENDGRID_API_KEY");
        if (string.IsNullOrWhiteSpace(sgKey))
            return Results.Problem("Envio de e-mail nao configurado no servidor.", statusCode: 500);

        var client = new SendGridClient(sgKey);
        var fromEmail = cfg["SendGrid:FromEmail"] ?? "operacional@globalprinter.com.br";
        var fromName = cfg["SendGrid:FromName"] ?? "Global Printer";
        var from = new EmailAddress(fromEmail, fromName);
        var to = new EmailAddress(normalizedEmail);
        var subject = "Codigo para redefinir senha";
        var plain = $"Seu codigo de verificacao e: {code}";
        var html = $"<p>Seu codigo de verificacao e: <strong>{code}</strong></p>";
        var msg = MailHelper.CreateSingleEmail(from, to, subject, plain, html);
        var response = await client.SendEmailAsync(msg);
        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Body.ReadAsStringAsync();
            Console.WriteLine($"[RESET] Falha SendGrid {((int)response.StatusCode)} para {normalizedEmail}: {errorBody}");
            return Results.Problem("Falha ao enviar o codigo por e-mail.", statusCode: 502);
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[RESET] Erro ao enviar codigo para {normalizedEmail}: {ex.Message}");
        return Results.Problem("Falha ao enviar o codigo por e-mail.", statusCode: 500);
    }

    return Results.Ok();
});

app.MapPost("/api/auth/verify-code", async (VerifyResetCodeRequest? request, IConfiguration cfg) =>
{
    if (request is null || string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrWhiteSpace(request.Code))
        return Results.BadRequest("Dados invalidos.");

    var email = request.Email.Trim();
    if (!int.TryParse(request.Code.Trim(), out var code))
        return Results.BadRequest("Codigo invalido.");

    await using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    var exists = await conn.ExecuteScalarAsync<int>(@"
        SELECT COUNT(1)
        FROM Senha
        WHERE LTRIM(RTRIM(Senha_email)) = @Email
          AND Senha_Codigo = @Code
          AND Senha_Status = 1",
        new { Email = email, Code = code });

    if (exists == 0)
        return Results.BadRequest("Codigo invalido ou expirado.");

    return Results.Ok();
});


app.MapPost("/api/auth/reset", async (ResetPasswordRequest? data, IConfiguration cfg) =>
{
    if (data is null || string.IsNullOrWhiteSpace(data.Email) || string.IsNullOrWhiteSpace(data.Code) || string.IsNullOrWhiteSpace(data.NewPassword))
        return Results.BadRequest("Dados invÃ¡lidos.");

    var email = data.Email.Trim();
    var newPwd = data.NewPassword.Trim();
    if (newPwd.Length == 0)
        return Results.BadRequest("Informe a nova senha.");

    if (newPwd.Length > 10)
        newPwd = newPwd.Substring(0, 10); // nchar(10)

    await using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    if (!int.TryParse(data.Code.Trim(), out var code))
        return Results.BadRequest("Codigo invalido.");

    var ok = await conn.ExecuteAsync(@"
        UPDATE Senha
        SET Senha_Senha = @newPwd, Senha_Codigo = NULL
        WHERE LTRIM(RTRIM(Senha_email)) = @Email
          AND Senha_Codigo = @Code
          AND Senha_Status = 1",
        new { Email = email, Code = code, newPwd });

    if (ok == 0)
        return Results.BadRequest("Codigo invalido ou expirado.");

    return Results.Ok();
});

app.MapPost("/api/whatsapp/send", async (
    WhatsAppSendRequest request,
    HttpContext ctx,
    IConfiguration cfg,
    ITwilioWhatsAppService twilioSvc,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.To) || string.IsNullOrWhiteSpace(request.Body))
        return Results.BadRequest(new { message = "Informe destino e mensagem." });

    var callbackUrl = !string.IsNullOrWhiteSpace(request.StatusCallbackUrl)
        ? request.StatusCallbackUrl.Trim()
        : BuildTwilioWebhookUrl(ctx, cfg, "/api/twilio/whatsapp/status");

    await using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));

    TwilioSendResult sendResult;
    try
    {
        sendResult = await twilioSvc.SendMessageAsync(request.To, request.Body, callbackUrl, request.MediaUrl, ct);
    }
    catch (Exception ex)
    {
        await InsertWhatsAppEventAsync(conn, "send_error", null, false, ex.ToString(), ct);
        return Results.Problem(ex.Message, statusCode: 502);
    }

    var now = DateTime.UtcNow;
    await conn.ExecuteAsync(@"
IF EXISTS (SELECT 1 FROM dbo.WhatsAppMessage WHERE ProviderMessageSid = @ProviderMessageSid)
BEGIN
    UPDATE dbo.WhatsAppMessage
       SET EmailXIdMessage = COALESCE(@EmailXIdMessage, EmailXIdMessage),
           ReferenceId = COALESCE(@ReferenceId, ReferenceId),
           ToPhoneNumber = @ToPhoneNumber,
           FromPhoneNumber = @FromPhoneNumber,
           Body = @Body,
           Direction = 'outbound',
           ProviderStatus = @ProviderStatus,
           RawResponse = @RawResponse,
           UpdatedAtUtc = @Now
     WHERE ProviderMessageSid = @ProviderMessageSid;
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
        @ToPhoneNumber,
        @FromPhoneNumber,
        @Body,
        'outbound',
        @ProviderMessageSid,
        @ProviderStatus,
        @RawResponse,
        @Now,
        @Now,
        CASE WHEN @ProviderStatus IN ('queued', 'accepted', 'scheduled', 'sending', 'sent') THEN @Now ELSE NULL END
    );
END",
        new
        {
            request.EmailXIdMessage,
            request.ReferenceId,
            ToPhoneNumber = NormalizePhone(request.To),
            FromPhoneNumber = cfg["Twilio:WhatsApp:FromNumber"],
            request.Body,
            ProviderMessageSid = sendResult.Sid,
            ProviderStatus = sendResult.Status,
            RawResponse = sendResult.RawResponse,
            Now = now
        });

    await InsertWhatsAppEventAsync(conn, "send", sendResult.Sid, true, sendResult.RawResponse, ct);

    return Results.Ok(new
    {
        sid = sendResult.Sid,
        status = sendResult.Status,
        statusCallbackUrl = callbackUrl
    });
}).RequireAuthorization();

app.MapPost("/api/whatsapp/send-template", async (
    WhatsAppTemplateSendRequest request,
    HttpContext ctx,
    IConfiguration cfg,
    ITwilioWhatsAppService twilioSvc,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.To) || string.IsNullOrWhiteSpace(request.ContentSid))
        return Results.BadRequest(new { message = "Informe destino e ContentSid." });

    var callbackUrl = !string.IsNullOrWhiteSpace(request.StatusCallbackUrl)
        ? request.StatusCallbackUrl.Trim()
        : BuildTwilioWebhookUrl(ctx, cfg, "/api/twilio/whatsapp/status");

    await using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));

    TwilioSendResult sendResult;
    try
    {
        sendResult = await twilioSvc.SendTemplateAsync(
            request.To,
            request.ContentSid,
            request.ContentVariables,
            callbackUrl,
            ct);
    }
    catch (Exception ex)
    {
        await InsertWhatsAppEventAsync(conn, "template_send_error", null, false, ex.ToString(), ct);
        return Results.Problem(ex.Message, statusCode: 502);
    }

    var now = DateTime.UtcNow;
    var rawRequest = JsonSerializer.Serialize(new
    {
        request.ContentSid,
        request.ContentVariables,
        request.EmailXIdMessage,
        request.ReferenceId
    });

    await conn.ExecuteAsync(@"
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
    StatusCallbackRaw,
    CreatedAtUtc,
    UpdatedAtUtc,
    SentAtUtc
)
VALUES
(
    @EmailXIdMessage,
    @ReferenceId,
    @ToPhoneNumber,
    @FromPhoneNumber,
    @Body,
    'outbound_template',
    @ProviderMessageSid,
    @ProviderStatus,
    @RawResponse,
    @RequestPayload,
    @Now,
    @Now,
    CASE WHEN @ProviderStatus IN ('queued', 'accepted', 'scheduled', 'sending', 'sent') THEN @Now ELSE NULL END
)",
        new
        {
            request.EmailXIdMessage,
            request.ReferenceId,
            ToPhoneNumber = NormalizePhone(request.To),
            FromPhoneNumber = cfg["Twilio:WhatsApp:FromNumber"],
            Body = request.ContentSid,
            ProviderMessageSid = sendResult.Sid,
            ProviderStatus = sendResult.Status,
            RawResponse = sendResult.RawResponse,
            RequestPayload = rawRequest,
            Now = now
        });

    await InsertWhatsAppEventAsync(conn, "template_send", sendResult.Sid, true, sendResult.RawResponse, ct);

    return Results.Ok(new
    {
        sid = sendResult.Sid,
        status = sendResult.Status,
        contentSid = request.ContentSid,
        statusCallbackUrl = callbackUrl
    });
}).RequireAuthorization();

app.MapPost("/api/communications/fallback-to-whatsapp", async (
    WhatsAppFallbackRequest request,
    HttpContext ctx,
    IConfiguration cfg,
    ITwilioWhatsAppService twilioSvc,
    CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.To))
        return Results.BadRequest(new { message = "Informe o número de destino." });

    if (string.IsNullOrWhiteSpace(request.Body) && string.IsNullOrWhiteSpace(request.EmailXIdMessage))
        return Results.BadRequest(new { message = "Informe a mensagem ou o X_Id_Message do e-mail." });

    await using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));

    var messageBody = request.Body?.Trim();
    if (string.IsNullOrWhiteSpace(messageBody) && !string.IsNullOrWhiteSpace(request.EmailXIdMessage))
    {
        messageBody = await conn.ExecuteScalarAsync<string?>(@"
SELECT TOP 1 CONCAT(
    'Olá, identificamos que o envio do comunicado por e-mail não foi concluído com sucesso. ',
    'Estamos reenviando este aviso por WhatsApp. Código: ',
    ISNULL(ec.codigo, ''),
    '.'
)
FROM Emails e
JOIN Email_Cliente ec ON ec.Id = e.Email_Cliente_Id
WHERE e.X_Id_Message = @xIdMessage",
            new { xIdMessage = request.EmailXIdMessage });
    }

    if (string.IsNullOrWhiteSpace(messageBody))
        return Results.BadRequest(new { message = "Não foi possível montar a mensagem de fallback." });

    var callbackUrl = !string.IsNullOrWhiteSpace(request.StatusCallbackUrl)
        ? request.StatusCallbackUrl.Trim()
        : BuildTwilioWebhookUrl(ctx, cfg, "/api/twilio/whatsapp/status");

    TwilioSendResult sendResult;
    try
    {
        sendResult = await twilioSvc.SendMessageAsync(request.To, messageBody, callbackUrl, request.MediaUrl, ct);
    }
    catch (Exception ex)
    {
        await InsertWhatsAppEventAsync(conn, "fallback_error", null, false, ex.ToString(), ct);
        return Results.Problem(ex.Message, statusCode: 502);
    }

    var now = DateTime.UtcNow;
    await conn.ExecuteAsync(@"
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
    @ToPhoneNumber,
    @FromPhoneNumber,
    @Body,
    'outbound',
    @ProviderMessageSid,
    @ProviderStatus,
    @RawResponse,
    @Now,
    @Now,
    CASE WHEN @ProviderStatus IN ('queued', 'accepted', 'scheduled', 'sending', 'sent') THEN @Now ELSE NULL END
)",
        new
        {
            request.EmailXIdMessage,
            request.ReferenceId,
            ToPhoneNumber = NormalizePhone(request.To),
            FromPhoneNumber = cfg["Twilio:WhatsApp:FromNumber"],
            Body = messageBody,
            ProviderMessageSid = sendResult.Sid,
            ProviderStatus = sendResult.Status,
            RawResponse = sendResult.RawResponse,
            Now = now
        });

    await InsertWhatsAppEventAsync(conn, "fallback_send", sendResult.Sid, true, sendResult.RawResponse, ct);

    return Results.Ok(new
    {
        sid = sendResult.Sid,
        status = sendResult.Status,
        emailXIdMessage = request.EmailXIdMessage
    });
}).RequireAuthorization();

app.MapPost("/api/twilio/whatsapp/status", async (
    HttpRequest request,
    IConfiguration cfg,
    CancellationToken ct) =>
{
    var form = await request.ReadFormAsync(ct);
    var signatureValid = ValidateTwilioRequest(request, form, cfg);
    if (ShouldRejectInvalidTwilioSignature(cfg, signatureValid))
        return Results.Unauthorized();

    var payload = FormToDictionary(form);
    var providerMessageSid = FirstNonEmpty(form["MessageSid"], form["SmsSid"]);
    var providerStatus = FirstNonEmpty(form["MessageStatus"], form["SmsStatus"]);
    var errorCode = FirstNonEmpty(form["ErrorCode"], form["ChannelStatusMessage"]);
    var errorMessage = FirstNonEmpty(form["ErrorMessage"], form["ChannelPrefix"]);
    var now = DateTime.UtcNow;

    await using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    await InsertWhatsAppEventAsync(conn, "status_callback", providerMessageSid, signatureValid, JsonSerializer.Serialize(payload), ct);

    await conn.ExecuteAsync(@"
IF EXISTS (SELECT 1 FROM dbo.WhatsAppMessage WHERE ProviderMessageSid = @ProviderMessageSid)
BEGIN
    UPDATE dbo.WhatsAppMessage
       SET ProviderStatus = COALESCE(@ProviderStatus, ProviderStatus),
           ErrorCode = @ErrorCode,
           ErrorMessage = @ErrorMessage,
           StatusCallbackRaw = @RawPayload,
           UpdatedAtUtc = @Now,
           SentAtUtc = CASE WHEN @ProviderStatus IN ('queued', 'accepted', 'scheduled', 'sending', 'sent') AND SentAtUtc IS NULL THEN @Now ELSE SentAtUtc END,
           DeliveredAtUtc = CASE WHEN @ProviderStatus = 'delivered' AND DeliveredAtUtc IS NULL THEN @Now ELSE DeliveredAtUtc END,
           ReadAtUtc = CASE WHEN @ProviderStatus = 'read' AND ReadAtUtc IS NULL THEN @Now ELSE ReadAtUtc END,
           FailedAtUtc = CASE WHEN @ProviderStatus IN ('failed', 'undelivered') AND FailedAtUtc IS NULL THEN @Now ELSE FailedAtUtc END
     WHERE ProviderMessageSid = @ProviderMessageSid;
END
ELSE
BEGIN
    INSERT INTO dbo.WhatsAppMessage
    (
        ToPhoneNumber,
        FromPhoneNumber,
        Direction,
        ProviderMessageSid,
        ProviderStatus,
        ErrorCode,
        ErrorMessage,
        StatusCallbackRaw,
        CreatedAtUtc,
        UpdatedAtUtc,
        SentAtUtc,
        DeliveredAtUtc,
        ReadAtUtc,
        FailedAtUtc
    )
    VALUES
    (
        @ToPhoneNumber,
        @FromPhoneNumber,
        'status_callback',
        @ProviderMessageSid,
        @ProviderStatus,
        @ErrorCode,
        @ErrorMessage,
        @RawPayload,
        @Now,
        @Now,
        CASE WHEN @ProviderStatus IN ('queued', 'accepted', 'scheduled', 'sending', 'sent') THEN @Now ELSE NULL END,
        CASE WHEN @ProviderStatus = 'delivered' THEN @Now ELSE NULL END,
        CASE WHEN @ProviderStatus = 'read' THEN @Now ELSE NULL END,
        CASE WHEN @ProviderStatus IN ('failed', 'undelivered') THEN @Now ELSE NULL END
    );
END",
        new
        {
            ProviderMessageSid = providerMessageSid,
            ProviderStatus = providerStatus,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            RawPayload = JsonSerializer.Serialize(payload),
            ToPhoneNumber = FirstNonEmpty(form["To"]),
            FromPhoneNumber = FirstNonEmpty(form["From"]),
            Now = now
        });

    return Results.Ok(new { received = true });
}).AllowAnonymous();

app.MapPost("/api/twilio/whatsapp/inbound", async (
    HttpRequest request,
    IConfiguration cfg,
    CancellationToken ct) =>
{
    var form = await request.ReadFormAsync(ct);
    var signatureValid = ValidateTwilioRequest(request, form, cfg);
    if (ShouldRejectInvalidTwilioSignature(cfg, signatureValid))
        return Results.Unauthorized();

    var payload = FormToDictionary(form);
    var providerMessageSid = FirstNonEmpty(form["MessageSid"], form["SmsSid"]);
    var body = FirstNonEmpty(form["Body"]);
    var from = FirstNonEmpty(form["From"]);
    var to = FirstNonEmpty(form["To"]);
    var profileName = FirstNonEmpty(form["ProfileName"]);
    var waId = FirstNonEmpty(form["WaId"]);
    var mediaCount = ParseInt(form["NumMedia"]);
    var now = DateTime.UtcNow;

    await using var conn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
    await InsertWhatsAppEventAsync(conn, "incoming_message", providerMessageSid, signatureValid, JsonSerializer.Serialize(payload), ct);

    await conn.ExecuteAsync(@"
INSERT INTO dbo.WhatsAppMessage
(
    ToPhoneNumber,
    FromPhoneNumber,
    Body,
    Direction,
    ProviderMessageSid,
    ProviderStatus,
    ProfileName,
    WaId,
    MediaCount,
    RawResponse,
    CreatedAtUtc,
    UpdatedAtUtc
)
VALUES
(
    @ToPhoneNumber,
    @FromPhoneNumber,
    @Body,
    'inbound',
    @ProviderMessageSid,
    'received',
    @ProfileName,
    @WaId,
    @MediaCount,
    @RawPayload,
    @Now,
    @Now
)",
        new
        {
            ToPhoneNumber = to,
            FromPhoneNumber = from,
            Body = body,
            ProviderMessageSid = providerMessageSid,
            ProfileName = profileName,
            WaId = waId,
            MediaCount = mediaCount,
            RawPayload = JsonSerializer.Serialize(payload),
            Now = now
        });

    var autoReplyEnabled = bool.TryParse(cfg["Twilio:WhatsApp:AutoReplyEnabled"], out var enabled) && enabled;
    var autoReplyMessage = cfg["Twilio:WhatsApp:AutoReplyMessage"];
    if (autoReplyEnabled && !string.IsNullOrWhiteSpace(autoReplyMessage))
    {
        var escaped = System.Security.SecurityElement.Escape(autoReplyMessage) ?? string.Empty;
        var twiml = $"""
<?xml version="1.0" encoding="UTF-8"?>
<Response>
  <Message>{escaped}</Message>
</Response>
""";
        return Results.Text(twiml, "text/xml", Encoding.UTF8);
    }

    return Results.Ok(new { received = true });
}).AllowAnonymous();


app.MapFallbackToFile("/index.html");

static async Task InsertWhatsAppEventAsync(
    IDbConnection conn,
    string eventType,
    string? providerMessageSid,
    bool signatureValid,
    string payload,
    CancellationToken ct)
{
    var cmd = new CommandDefinition(@"
INSERT INTO dbo.WhatsAppWebhookEvent
(
    EventType,
    ProviderMessageSid,
    SignatureValid,
    Payload,
    CreatedAtUtc
)
VALUES
(
    @EventType,
    @ProviderMessageSid,
    @SignatureValid,
    @Payload,
    @CreatedAtUtc
)",
        new
        {
            EventType = eventType,
            ProviderMessageSid = providerMessageSid,
            SignatureValid = signatureValid,
            Payload = payload,
            CreatedAtUtc = DateTime.UtcNow
        },
        cancellationToken: ct);

    await conn.ExecuteAsync(cmd);
}

static async Task InsertComunicadoEspecialEventAsync(
    IDbConnection conn,
    long registroId,
    string eventType,
    string? providerId,
    string? rawJson,
    CancellationToken ct)
{
    var cmd = new CommandDefinition(@"
IF EXISTS (SELECT 1 FROM dbo.ComunicadoEspecial_Registro WHERE RegistroId = @RegistroId)
BEGIN
    INSERT INTO dbo.ComunicadoEspecial_Evento
    (
        RegistroId,
        EventType,
        EventAt,
        ProviderId,
        RawJson,
        CreatedAt
    )
    VALUES
    (
        @RegistroId,
        @EventType,
        SYSUTCDATETIME(),
        @ProviderId,
        @RawJson,
        SYSUTCDATETIME()
    );

    UPDATE dbo.ComunicadoEspecial_Registro
       SET LastEventAt = SYSUTCDATETIME(),
           UpdatedAt = SYSUTCDATETIME()
     WHERE RegistroId = @RegistroId;
END",
        new
        {
            RegistroId = registroId,
            EventType = eventType,
            ProviderId = providerId,
            RawJson = rawJson
        },
        cancellationToken: ct);

    await conn.ExecuteAsync(cmd);
}

static async Task InsertWhatsAppMessageAsync(
    IDbConnection conn,
    string? emailXIdMessage,
    string? referenceId,
    string? toPhoneNumber,
    string? fromPhoneNumber,
    string? body,
    string direction,
    string providerMessageSid,
    string providerStatus,
    string rawResponse,
    CancellationToken ct)
{
    var cmd = new CommandDefinition(@"
IF EXISTS (SELECT 1 FROM dbo.WhatsAppMessage WITH (UPDLOCK, HOLDLOCK) WHERE ProviderMessageSid = @ProviderMessageSid)
BEGIN
    UPDATE dbo.WhatsAppMessage
       SET EmailXIdMessage = COALESCE(@EmailXIdMessage, EmailXIdMessage),
           ReferenceId = COALESCE(@ReferenceId, ReferenceId),
           ToPhoneNumber = COALESCE(@ToPhoneNumber, ToPhoneNumber),
           FromPhoneNumber = COALESCE(@FromPhoneNumber, FromPhoneNumber),
           Body = COALESCE(@Body, Body),
           Direction = COALESCE(@Direction, Direction),
           ProviderStatus = COALESCE(@ProviderStatus, ProviderStatus),
           RawResponse = COALESCE(@RawResponse, RawResponse),
           UpdatedAtUtc = SYSUTCDATETIME(),
           SentAtUtc = COALESCE(SentAtUtc, SYSUTCDATETIME())
     WHERE ProviderMessageSid = @ProviderMessageSid;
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
        @ToPhoneNumber,
        @FromPhoneNumber,
        @Body,
        @Direction,
        @ProviderMessageSid,
        @ProviderStatus,
        @RawResponse,
        SYSUTCDATETIME(),
        SYSUTCDATETIME(),
        SYSUTCDATETIME()
    );
END",
        new
        {
            EmailXIdMessage = emailXIdMessage,
            ReferenceId = referenceId,
            ToPhoneNumber = toPhoneNumber,
            FromPhoneNumber = fromPhoneNumber,
            Body = body,
            Direction = direction,
            ProviderMessageSid = providerMessageSid,
            ProviderStatus = providerStatus,
            RawResponse = rawResponse
        },
        cancellationToken: ct);

    await conn.ExecuteAsync(cmd);
}

static async Task HandleComunicadoEspecialWhatsAppInboundAsync(
    IDbConnection conn,
    string telefone,
    string inboundText,
    string? providerMessageId,
    string rawPayload,
    IConfiguration cfg,
    IEvolutionWhatsAppService evolutionSvc,
    IAzureBlobService blobSvc,
    ICertificateComunicadoNovoService certSvc,
    CancellationToken ct)
{
    var telefoneVariants = BuildBrazilPhoneLookupVariants(telefone);
    var flow = await conn.QueryFirstOrDefaultAsync(new CommandDefinition(@"
SELECT TOP 1
    f.RegistroId,
    f.ConsentStatus,
    r.XIdMessage,
    r.Codigo,
    r.NomeOperadora,
    r.NomeEmpresa
FROM dbo.ComunicadoEspecial_WhatsAppFluxo f WITH (NOLOCK)
JOIN dbo.ComunicadoEspecial_Registro r WITH (NOLOCK) ON r.RegistroId = f.RegistroId
WHERE f.TelefoneWhatsapp IN @Telefones
  AND f.ConsentStatus IN ('Pending', 'Accepted')
ORDER BY
    CASE WHEN f.ConsentStatus = 'Pending' THEN 0 ELSE 1 END,
    f.UpdatedAt DESC;",
        new { Telefones = telefoneVariants },
        cancellationToken: ct));

    if (flow is null)
        return;

    var registroId = (long)flow.RegistroId;
    var normalized = NormalizeInboundConsent(inboundText);

    await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_WhatsAppFluxo
   SET LastInboundText = @LastInboundText,
       LastProviderId = COALESCE(@ProviderMessageId, LastProviderId),
       UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;",
        new
        {
            RegistroId = registroId,
            LastInboundText = inboundText.Length > 1000 ? inboundText[..1000] : inboundText,
            ProviderMessageId = providerMessageId
        },
        cancellationToken: ct));

    await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_inbound", providerMessageId, rawPayload, ct);

    if (normalized == "rejected")
    {
        await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_WhatsAppFluxo
   SET ConsentStatus = 'Rejected',
       Step = 'rejected',
       RejectedAt = SYSUTCDATETIME(),
       UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;",
            new { RegistroId = registroId },
            cancellationToken: ct));

        var rejectBody = "Entendido. Nao enviaremos os detalhes deste comunicado por WhatsApp. Obrigado pelo retorno.";
        var rejectResult = await evolutionSvc.SendTextAsync(telefone, rejectBody, ct);
        var rejectId = rejectResult.MessageId ?? $"evolution:{Guid.NewGuid():N}";
        await InsertWhatsAppMessageAsync(conn, (string?)flow.XIdMessage, registroId.ToString(CultureInfo.InvariantCulture), telefone, cfg["Evolution:Instance"], rejectBody, "outbound_evolution_rejected", rejectId, rejectResult.Status, rejectResult.RawResponse, ct);
        await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_rejected", rejectId, rejectResult.RawResponse, ct);
        return;
    }

    if (normalized != "accepted")
    {
        var promptBody = "Para continuar, responda ACEITO. Se nao autorizar o envio por WhatsApp, responda NAO ACEITO.";
        var promptResult = await evolutionSvc.SendTextAsync(telefone, promptBody, ct);
        var promptId = promptResult.MessageId ?? $"evolution:{Guid.NewGuid():N}";
        await InsertWhatsAppMessageAsync(conn, (string?)flow.XIdMessage, registroId.ToString(CultureInfo.InvariantCulture), telefone, cfg["Evolution:Instance"], promptBody, "outbound_evolution_consent_prompt", promptId, promptResult.Status, promptResult.RawResponse, ct);
        await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_consent_prompt", promptId, promptResult.RawResponse, ct);
        return;
    }

    await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_WhatsAppFluxo
   SET ConsentStatus = 'Accepted',
       Step = 'accepted',
       AcceptedAt = COALESCE(AcceptedAt, SYSUTCDATETIME()),
       UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;",
        new { RegistroId = registroId },
        cancellationToken: ct));

    var operadora = ((string?)flow.NomeOperadora)?.Trim();
    if (string.IsNullOrWhiteSpace(operadora))
        operadora = "Hapvida";

    var privacyBody = $@"Protecao e Privacidade dos Seus Dados

A {operadora} reforca seu compromisso com a seguranca e a privacidade das suas informacoes pessoais.

Disponibilizamos nossa Politica de Privacidade, onde voce encontra, de forma clara e transparente, quais dados coletamos durante sua jornada conosco, alem de outras informacoes importantes sobre como tratamos esses dados.

Agradecemos pelo seu aceite!

Conforme informado, seguem as informacoes detalhadas.

Caso necessite de esclarecimentos, utilize os canais de atendimento indicados no material encaminhado.";

    var privacyResult = await evolutionSvc.SendTextAsync(telefone, privacyBody, ct);
    var privacyId = privacyResult.MessageId ?? $"evolution:{Guid.NewGuid():N}";
    await InsertWhatsAppMessageAsync(conn, (string?)flow.XIdMessage, registroId.ToString(CultureInfo.InvariantCulture), telefone, cfg["Evolution:Instance"], privacyBody, "outbound_evolution_privacy", privacyId, privacyResult.Status, privacyResult.RawResponse, ct);
    await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_privacy_sent", privacyId, privacyResult.RawResponse, ct);

    var jsonNames = new[]
    {
        ((string?)flow.XIdMessage)?.Trim(),
        ((string?)flow.Codigo)?.Trim()
    }
    .Where(x => !string.IsNullOrWhiteSpace(x))
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToList();

    var jsonFound = false;
    foreach (var jsonName in jsonNames)
    {
        var jsonBytes = await TryReadComunicadoJsonBytesAsync(blobSvc, jsonName, ct);
        if (jsonBytes is null)
            continue;

        jsonFound = true;

        var html = ExtractComunicadoHtml(jsonBytes);
        var text = HtmlToWhatsAppText(html);
        if (!string.IsNullOrWhiteSpace(text))
        {
            var detailBody = LimitWhatsAppText(text, 3800);
            var detailResult = await evolutionSvc.SendTextAsync(telefone, detailBody, ct);
            var detailId = detailResult.MessageId ?? $"evolution:{Guid.NewGuid():N}";
            await InsertWhatsAppMessageAsync(conn, (string?)flow.XIdMessage, registroId.ToString(CultureInfo.InvariantCulture), telefone, cfg["Evolution:Instance"], detailBody, "outbound_evolution_details", detailId, detailResult.Status, detailResult.RawResponse, ct);
            await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_details_sent", detailId, detailResult.RawResponse, ct);
        }
        else
        {
            await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_json_html_empty", null, JsonSerializer.Serialize(new { jsonName }), ct);
        }

        if (!string.IsNullOrWhiteSpace(html))
        {
            var letterPdfPath = await certSvc.TryGenerateHtmlPdfAsync(html, $"whatsapp_carta_{jsonName}", ct);
            if (!string.IsNullOrWhiteSpace(letterPdfPath) && System.IO.File.Exists(letterPdfPath))
            {
                var pdf = await System.IO.File.ReadAllBytesAsync(letterPdfPath, ct);
                if (pdf.Length > 0)
                {
                    var base64 = Convert.ToBase64String(pdf);
                    var fileName = $"{jsonName}_carta.pdf";
                    var mediaResult = await evolutionSvc.SendMediaAsync(telefone, "document", "application/pdf", fileName, base64, "Carta do comunicado", ct);
                    var mediaId = mediaResult.MessageId ?? $"evolution:{Guid.NewGuid():N}";
                    await InsertWhatsAppMessageAsync(conn, (string?)flow.XIdMessage, registroId.ToString(CultureInfo.InvariantCulture), telefone, cfg["Evolution:Instance"], "Carta do comunicado", "outbound_evolution_document", mediaId, mediaResult.Status, mediaResult.RawResponse, ct);
                    await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_letter_sent", mediaId, mediaResult.RawResponse, ct);
                }
            }
            else
            {
                await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_letter_pdf_error", null, JsonSerializer.Serialize(new { jsonName }), ct);
            }
        }

        break;
    }

    if (!jsonFound)
    {
        await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_json_not_found", null, JsonSerializer.Serialize(new { jsonNames }), ct);
    }

    await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_WhatsAppFluxo
   SET Step = 'details_sent',
       UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;",
        new { RegistroId = registroId },
        cancellationToken: ct));
}

static async Task ContinueAcceptedWhatsAppFlowAsync(
    SqlConnection conn,
    long registroId,
    string telefone,
    dynamic flow,
    IConfiguration cfg,
    IEvolutionWhatsAppService evolutionSvc,
    IAzureBlobService blobSvc,
    ICertificateComunicadoNovoService certSvc,
    CancellationToken ct)
{
    var operadora = ((string?)flow.NomeOperadora)?.Trim();
    if (string.IsNullOrWhiteSpace(operadora))
        operadora = "Hapvida";

    var privacyBody = $@"Protecao e Privacidade dos Seus Dados

A {operadora} reforca seu compromisso com a seguranca e a privacidade das suas informacoes pessoais.

Disponibilizamos nossa Politica de Privacidade, onde voce encontra, de forma clara e transparente, quais dados coletamos durante sua jornada conosco, alem de outras informacoes importantes sobre como tratamos esses dados.

Agradecemos pelo seu aceite!

Conforme informado, seguem as informacoes detalhadas.

Caso necessite de esclarecimentos, utilize os canais de atendimento indicados no material encaminhado.";

    var privacyResult = await evolutionSvc.SendTextAsync(telefone, privacyBody, ct);
    var privacyId = privacyResult.MessageId ?? $"evolution:{Guid.NewGuid():N}";
    await InsertWhatsAppMessageAsync(conn, (string?)flow.XIdMessage, registroId.ToString(CultureInfo.InvariantCulture), telefone, cfg["Evolution:Instance"], privacyBody, "outbound_evolution_privacy", privacyId, privacyResult.Status, privacyResult.RawResponse, ct);
    await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_privacy_sent", privacyId, privacyResult.RawResponse, ct);

    var jsonNames = new[]
    {
        ((string?)flow.XIdMessage)?.Trim(),
        ((string?)flow.Codigo)?.Trim()
    }
    .Where(x => !string.IsNullOrWhiteSpace(x))
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToList();

    var jsonFound = false;
    foreach (var jsonName in jsonNames)
    {
        var jsonBytes = await TryReadComunicadoJsonBytesAsync(blobSvc, jsonName, ct);
        if (jsonBytes is null)
            continue;

        jsonFound = true;

        var html = ExtractComunicadoHtml(jsonBytes);
        var text = HtmlToWhatsAppText(html);
        if (!string.IsNullOrWhiteSpace(text))
        {
            var detailBody = LimitWhatsAppText(text, 3800);
            var detailResult = await evolutionSvc.SendTextAsync(telefone, detailBody, ct);
            var detailId = detailResult.MessageId ?? $"evolution:{Guid.NewGuid():N}";
            await InsertWhatsAppMessageAsync(conn, (string?)flow.XIdMessage, registroId.ToString(CultureInfo.InvariantCulture), telefone, cfg["Evolution:Instance"], detailBody, "outbound_evolution_details", detailId, detailResult.Status, detailResult.RawResponse, ct);
            await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_details_sent", detailId, detailResult.RawResponse, ct);
        }
        else
        {
            await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_json_html_empty", null, JsonSerializer.Serialize(new { jsonName }), ct);
        }

        if (!string.IsNullOrWhiteSpace(html))
        {
            var letterPdfPath = await certSvc.TryGenerateHtmlPdfAsync(html, $"whatsapp_carta_{jsonName}", ct);
            if (!string.IsNullOrWhiteSpace(letterPdfPath) && System.IO.File.Exists(letterPdfPath))
            {
                var pdf = await System.IO.File.ReadAllBytesAsync(letterPdfPath, ct);
                if (pdf.Length > 0)
                {
                    var base64 = Convert.ToBase64String(pdf);
                    var fileName = $"{jsonName}_carta.pdf";
                    var mediaResult = await evolutionSvc.SendMediaAsync(telefone, "document", "application/pdf", fileName, base64, "Carta do comunicado", ct);
                    var mediaId = mediaResult.MessageId ?? $"evolution:{Guid.NewGuid():N}";
                    await InsertWhatsAppMessageAsync(conn, (string?)flow.XIdMessage, registroId.ToString(CultureInfo.InvariantCulture), telefone, cfg["Evolution:Instance"], "Carta do comunicado", "outbound_evolution_document", mediaId, mediaResult.Status, mediaResult.RawResponse, ct);
                    await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_letter_sent", mediaId, mediaResult.RawResponse, ct);
                }
            }
            else
            {
                await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_letter_pdf_error", null, JsonSerializer.Serialize(new { jsonName }), ct);
            }
        }

        break;
    }

    if (!jsonFound)
    {
        await InsertComunicadoEspecialEventAsync(conn, registroId, "whatsapp_json_not_found", null, JsonSerializer.Serialize(new { jsonNames }), ct);
    }

    await conn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.ComunicadoEspecial_WhatsAppFluxo
   SET Step = 'details_sent',
       UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;",
        new { RegistroId = registroId },
        cancellationToken: ct));
}
static bool ValidateTwilioRequest(HttpRequest request, IFormCollection form, IConfiguration cfg)
{
    var authToken = cfg["Twilio:WhatsApp:AuthToken"];
    if (string.IsNullOrWhiteSpace(authToken))
        return true;

    var expectedSignature = request.Headers["X-Twilio-Signature"].ToString();
    if (string.IsNullOrWhiteSpace(expectedSignature))
        return false;

    var urlOverride = cfg["Twilio:WhatsApp:WebhookUrlBase"];
    var requestUrl = string.IsNullOrWhiteSpace(urlOverride)
        ? request.GetDisplayUrl()
        : CombineUrl(urlOverride, $"{request.Path}{request.QueryString}");

    var builder = new StringBuilder(requestUrl);
    foreach (var item in form.OrderBy(k => k.Key, StringComparer.Ordinal))
    {
        foreach (var value in item.Value.OrderBy(v => v, StringComparer.Ordinal))
        {
            builder.Append(item.Key);
            builder.Append(value);
        }
    }

    using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(authToken));
    var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(builder.ToString()));
    var computed = Convert.ToBase64String(hash);
    return string.Equals(computed, expectedSignature, StringComparison.Ordinal);
}

static bool ShouldRejectInvalidTwilioSignature(IConfiguration cfg, bool signatureValid)
{
    var validate = cfg["Twilio:WhatsApp:ValidateWebhookSignature"];
    if (!bool.TryParse(validate, out var enabled))
        enabled = true;

    return enabled && !signatureValid;
}

static string? BuildTwilioWebhookUrl(HttpContext ctx, IConfiguration cfg, string path)
{
    var baseUrl = cfg["Twilio:WhatsApp:PublicBaseUrl"];
    if (!string.IsNullOrWhiteSpace(baseUrl))
        return CombineUrl(baseUrl, path);

    if (!ctx.Request.Host.HasValue)
        return null;

    return $"{ctx.Request.Scheme}://{ctx.Request.Host}{path}";
}

static string CombineUrl(string baseUrl, string path)
{
    return $"{baseUrl.TrimEnd('/')}/{path.TrimStart('/')}";
}

static Dictionary<string, string> FormToDictionary(IFormCollection form)
{
    return form.ToDictionary(k => k.Key, v => v.Value.ToString(), StringComparer.OrdinalIgnoreCase);
}

static string? FirstNonEmpty(params Microsoft.Extensions.Primitives.StringValues[] values)
{
    foreach (var value in values)
    {
        var text = value.ToString();
        if (!string.IsNullOrWhiteSpace(text))
            return text.Trim();
    }

    return null;
}

static int ParseInt(Microsoft.Extensions.Primitives.StringValues value)
{
    return int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
}

static string? NormalizePhone(string? value)
{
    if (string.IsNullOrWhiteSpace(value))
        return null;

    var trimmed = value.Trim();
    return trimmed.StartsWith("whatsapp:", StringComparison.OrdinalIgnoreCase)
        ? trimmed["whatsapp:".Length..]
        : trimmed;
}

static string? NormalizeBrazilPhoneForStorage(string? value)
{
    if (string.IsNullOrWhiteSpace(value))
        return null;

    var digits = new string(value.Where(char.IsDigit).ToArray());
    if (string.IsNullOrWhiteSpace(digits))
        return null;

    if (digits.Length < 10)
        throw new ArgumentException("Telefone deve conter DDD e numero.");

    return digits.StartsWith("55", StringComparison.Ordinal) ? digits : "55" + digits;
}

static string[] BuildBrazilPhoneLookupVariants(string? value)
{
    var normalized = NormalizeBrazilPhoneForStorage(value);
    if (string.IsNullOrWhiteSpace(normalized))
        return Array.Empty<string>();

    var variants = new HashSet<string>(StringComparer.Ordinal) { normalized };

    if (normalized.StartsWith("55", StringComparison.Ordinal))
    {
        if (normalized.Length == 13)
            variants.Add(normalized.Remove(4, 1));
        else if (normalized.Length == 12)
            variants.Add(normalized.Insert(4, "9"));
    }

    return variants.ToArray();
}

static string? TryGetString(JsonElement element, string propertyName)
{
    return element.ValueKind == JsonValueKind.Object &&
           element.TryGetProperty(propertyName, out var value) &&
           value.ValueKind != JsonValueKind.Null &&
           value.ValueKind != JsonValueKind.Undefined
        ? value.ToString()
        : null;
}

static string? TryReadEvolutionMessageId(JsonElement item)
{
    if (item.ValueKind != JsonValueKind.Object)
        return null;

    if (item.TryGetProperty("key", out var key))
    {
        var keyId = TryGetString(key, "id");
        if (!string.IsNullOrWhiteSpace(keyId))
            return keyId;
    }

    if (item.TryGetProperty("message", out var message) &&
        message.ValueKind == JsonValueKind.Object &&
        message.TryGetProperty("key", out var messageKey))
    {
        var messageKeyId = TryGetString(messageKey, "id");
        if (!string.IsNullOrWhiteSpace(messageKeyId))
            return messageKeyId;
    }

    return TryGetString(item, "id") ?? TryGetString(item, "messageId");
}

static string? TryReadEvolutionStatus(JsonElement item, string? eventName)
{
    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("update", out var update))
    {
        var statusRaw = TryGetString(update, "status");
        if (int.TryParse(statusRaw, out var status))
        {
            return status switch
            {
                1 => "sent",
                2 => "delivered",
                3 => "read",
                4 => "played",
                _ => statusRaw
            };
        }

        if (!string.IsNullOrWhiteSpace(statusRaw))
            return statusRaw;
    }

    if (!string.IsNullOrWhiteSpace(eventName) &&
        eventName.Contains("MESSAGES_UPSERT", StringComparison.OrdinalIgnoreCase))
        return "received";

    return eventName;
}

static string? TryReadEvolutionInboundText(JsonElement item)
{
    if (item.ValueKind != JsonValueKind.Object ||
        !item.TryGetProperty("message", out var message) ||
        message.ValueKind != JsonValueKind.Object)
        return null;

    var direct = TryGetString(message, "conversation");
    if (!string.IsNullOrWhiteSpace(direct))
        return direct;

    if (message.TryGetProperty("extendedTextMessage", out var extended))
    {
        var text = TryGetString(extended, "text");
        if (!string.IsNullOrWhiteSpace(text))
            return text;
    }

    if (message.TryGetProperty("buttonsResponseMessage", out var buttons))
    {
        var selected = TryGetString(buttons, "selectedButtonId") ?? TryGetString(buttons, "selectedDisplayText");
        if (!string.IsNullOrWhiteSpace(selected))
            return selected;
    }

    if (message.TryGetProperty("templateButtonReplyMessage", out var templateButton))
    {
        var selected = TryGetString(templateButton, "selectedId") ?? TryGetString(templateButton, "selectedDisplayText");
        if (!string.IsNullOrWhiteSpace(selected))
            return selected;
    }

    if (message.TryGetProperty("listResponseMessage", out var listResponse))
    {
        if (listResponse.TryGetProperty("singleSelectReply", out var singleSelect))
        {
            var selected = TryGetString(singleSelect, "selectedRowId");
            if (!string.IsNullOrWhiteSpace(selected))
                return selected;
        }

        var title = TryGetString(listResponse, "title");
        if (!string.IsNullOrWhiteSpace(title))
            return title;
    }

    return null;
}

static string? TryReadEvolutionPollSelection(JsonElement item)
{
    if (item.ValueKind != JsonValueKind.Object)
        return null;

    if (item.TryGetProperty("pollUpdates", out var pollUpdates) &&
        pollUpdates.ValueKind == JsonValueKind.Array)
    {
        foreach (var update in pollUpdates.EnumerateArray())
        {
            var name = TryGetString(update, "name");
            if (string.IsNullOrWhiteSpace(name))
                continue;

            if (update.TryGetProperty("voters", out var voters) &&
                voters.ValueKind == JsonValueKind.Array &&
                voters.GetArrayLength() > 0)
                return name;
        }
    }

    if (item.TryGetProperty("message", out var message) &&
        message.ValueKind == JsonValueKind.Object &&
        message.TryGetProperty("pollUpdateMessage", out var pollUpdate) &&
        pollUpdate.ValueKind == JsonValueKind.Object &&
        pollUpdate.TryGetProperty("vote", out var vote) &&
        vote.ValueKind == JsonValueKind.Object &&
        vote.TryGetProperty("selectedOptions", out var selectedOptions) &&
        selectedOptions.ValueKind == JsonValueKind.Array)
    {
        foreach (var selected in selectedOptions.EnumerateArray())
        {
            var value = selected.ValueKind == JsonValueKind.String
                ? selected.GetString()
                : selected.ToString();

            if (!string.IsNullOrWhiteSpace(value))
                return value;
        }
    }

    return null;
}

static string NormalizeInboundConsent(string text)
{
    var normalized = RemoveDiacritics(text).Trim().ToUpperInvariant();
    normalized = normalized.Replace("_", " ").Replace("-", " ");
    normalized = Regex.Replace(normalized, @"\s+", " ");

    if (normalized.Contains("NAO ACEITO", StringComparison.Ordinal) ||
        normalized.Contains("N ACEITO", StringComparison.Ordinal) ||
        normalized.Contains("RECUSO", StringComparison.Ordinal) ||
        normalized.Contains("NAO AUTORIZO", StringComparison.Ordinal))
        return "rejected";

    if (normalized.Contains("ACEITO", StringComparison.Ordinal) ||
        normalized.Contains("AUTORIZO", StringComparison.Ordinal) ||
        normalized == "SIM")
        return "accepted";

    return "unknown";
}

static string RemoveDiacritics(string text)
{
    if (string.IsNullOrWhiteSpace(text))
        return string.Empty;

    var normalized = text.Normalize(NormalizationForm.FormD);
    var sb = new StringBuilder(normalized.Length);
    foreach (var c in normalized)
    {
        if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            sb.Append(c);
    }
    return sb.ToString().Normalize(NormalizationForm.FormC);
}

static async Task<byte[]?> TryReadComunicadoJsonBytesAsync(IAzureBlobService blobSvc, string xIdMessage, CancellationToken ct)
{
    foreach (var candidate in BuildComunicadoJsonCandidates(xIdMessage))
    {
        await using var stream = await blobSvc.TryDownloadAsync(candidate, ct);
        if (stream is null)
            continue;

        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct);
        return ms.ToArray();
    }

    return null;
}

static List<string> BuildComunicadoJsonCandidates(string raw)
{
    var s = (raw ?? string.Empty).Trim();
    if (s.StartsWith("/", StringComparison.Ordinal))
        s = s.TrimStart('/');

    var hasComunicadosPrefix = s.StartsWith("COMUNICADOS/", StringComparison.OrdinalIgnoreCase);
    string InComunicados(string name) => hasComunicadosPrefix ? name : $"COMUNICADOS/{name}";

    var list = new List<string>();
    if (s.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
    {
        list.Add(InComunicados(s));
        list.Add(s);
    }
    else
    {
        list.Add(InComunicados(s + ".json"));
        list.Add(InComunicados(s + ".Json"));
        list.Add(InComunicados(s + ".JSON"));
        list.Add(s + ".json");
    }

    return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}

static string ExtractComunicadoHtml(byte[] jsonBytes)
{
    try
    {
        using var doc = JsonDocument.Parse(jsonBytes);
        var root = doc.RootElement;
        if (!root.TryGetProperty("notificacao", out var notificacao) ||
            !notificacao.TryGetProperty("personalizations", out var personalizations) ||
            personalizations.ValueKind != JsonValueKind.Array ||
            personalizations.GetArrayLength() == 0)
            return string.Empty;

        var first = personalizations[0];
        if (!first.TryGetProperty("dynamic_template_data", out var data))
            return string.Empty;

        return TryGetString(data, "HTML") ?? string.Empty;
    }
    catch
    {
        return string.Empty;
    }
}

static string HtmlToWhatsAppText(string html)
{
    if (string.IsNullOrWhiteSpace(html))
        return string.Empty;

    var text = html;
    text = Regex.Replace(text, @"<\s*(br|/p|/div|/tr|/table|/h[1-6])\b[^>]*>", "\n", RegexOptions.IgnoreCase);
    text = Regex.Replace(text, @"<\s*(style|script)\b[^>]*>.*?<\s*/\s*\1\s*>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);
    text = Regex.Replace(text, @"<[^>]+>", " ");
    text = WebUtility.HtmlDecode(text);
    text = RemoveDiacritics(text);
    text = Regex.Replace(text, @"[ \t]+", " ");
    text = Regex.Replace(text, @"\n\s+", "\n");
    text = Regex.Replace(text, @"\n{3,}", "\n\n");
    return text.Trim();
}

static string LimitWhatsAppText(string text, int maxLength)
{
    if (string.IsNullOrWhiteSpace(text) || text.Length <= maxLength)
        return text;

    return text[..Math.Max(0, maxLength - 80)].Trim() + "\n\nMensagem resumida. Consulte a carta em PDF para o conteudo completo.";
}

static bool HasValidFixedHash(HttpRequest request, IConfiguration cfg)
{
    var expectedHash = cfg["Auth:FixedHashes:NotificacaoCertificadoEmail"];
    if (string.IsNullOrWhiteSpace(expectedHash))
        return false;

    var providedHash = request.Headers["X-Certificado-Hash"].ToString();
    if (string.IsNullOrWhiteSpace(providedHash))
        return false;

    var expectedBytes = Encoding.UTF8.GetBytes(expectedHash.Trim());
    var providedBytes = Encoding.UTF8.GetBytes(providedHash.Trim());
    return CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
}

static async Task<byte[]?> TryLoadNotificationJsonAsync(IAzureBlobService blobSvc, string notif, string? arquivoOriginal, CancellationToken ct)
{
    foreach (var candidate in BuildNotificationJsonCandidates(notif, arquivoOriginal))
    {
        await using var stream = await blobSvc.TryDownloadAsync(candidate, ct);
        if (stream is null)
            continue;

        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct);
        return ms.ToArray();
    }

    return null;
}

static async Task<string?> TryGetNotificationOriginalFileNameAsync(IConfiguration cfg, string notif, CancellationToken ct)
{
    var codigo = NormalizeNotificationCode(notif);
    if (string.IsNullOrWhiteSpace(codigo))
        return null;

    try
    {
        await using var cn = new SqlConnection(cfg.GetConnectionString("DefaultConnection"));
        return await cn.QueryFirstOrDefaultAsync<string?>(@"SELECT TOP 1 ea.Arquivo_Nome
                                                           FROM Emails e
                                                           JOIN Email_Arquivo ea ON e.Arquivo_id = ea.Arquivo_Id
                                                           JOIN Email_Cliente ec ON e.Email_Cliente_Id = ec.Id
                                                           WHERE ec.codigo = @codigo
                                                           ORDER BY e.dtEnvio DESC",
            new { codigo });
    }
    catch
    {
        return null;
    }
}

static bool HasAllowedNotificationEvent(JsonDocument json)
{
    if (!json.RootElement.TryGetProperty("eventos", out var arr) || arr.ValueKind != JsonValueKind.Array)
        return false;

    foreach (var e in arr.EnumerateArray())
    {
        var ev = e.TryGetProperty("event", out var v) ? v.GetString()?.ToLowerInvariant() : null;
        if (ev == "delivered" || ev == "open" || ev == "click")
            return true;
    }

    return false;
}

static List<string> BuildNotificationJsonCandidates(string raw, string? arquivoOriginal)
{
    var list = new List<string>();
    var jsonNames = BuildNotificationJsonFileNames(raw);
    var originalFolder = ExtractOriginalNotificationFolderName(arquivoOriginal);

    if (!string.IsNullOrWhiteSpace(originalFolder))
    {
        foreach (var jsonName in jsonNames)
            list.Add($"/NOT PROCESSANDO/JOIN/{originalFolder}/{jsonName}");
    }

    foreach (var jsonName in jsonNames)
        list.Add($"/NOT PROCESSANDO/JOIN/Legacy/{jsonName}");

    list.AddRange(jsonNames);

    return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}

static List<string> BuildNotificationJsonFileNames(string raw)
{
    var s = (raw ?? string.Empty).Trim();
    var list = new List<string>();
    if (s.EndsWith(".json", StringComparison.Ordinal) || s.EndsWith(".Json", StringComparison.Ordinal))
    {
        list.Add(s);
        if (!s.StartsWith("N", StringComparison.OrdinalIgnoreCase))
        {
            var idx = s.LastIndexOf('.');
            if (idx > 0)
            {
                var baseName = s.Substring(0, idx);
                var ext = s.Substring(idx);
                list.Add("N" + baseName + ext);
            }
        }
    }
    else
    {
        var baseName = s.StartsWith("N", StringComparison.OrdinalIgnoreCase) ? s : ("N" + s);
        list.Add(baseName + ".json");
        list.Add(baseName + ".Json");
        list.Add(baseName + ".JSON");
    }

    return list.Distinct(StringComparer.Ordinal).ToList();
}

static string NormalizeNotificationCode(string raw)
{
    var s = (raw ?? string.Empty).Trim();
    var fileName = s.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? s;
    if (fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        fileName = fileName[..fileName.LastIndexOf('.')];
    if (fileName.StartsWith("N", StringComparison.OrdinalIgnoreCase))
        fileName = fileName[1..];
    return fileName.Trim();
}

static string? ExtractOriginalNotificationFolderName(string? arquivoOriginal)
{
    var s = (arquivoOriginal ?? string.Empty).Trim();
    if (string.IsNullOrWhiteSpace(s))
        return null;

    return s.Replace('\\', '/')
            .Trim('/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault();
}

static string BuildWhatsAppCertificateEvidenceHtml(WhatsAppCertificateEvidence e)
{
    static string H(string? value) => WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(value) ? "-" : value.Trim());
    static string D(DateTime? value) => value.HasValue ? value.Value.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.GetCultureInfo("pt-BR")) : "-";
    static string Row(string label, string value) => $"<tr><th>{H(label)}</th><td>{value}</td></tr>";

    var telefone = !string.IsNullOrWhiteSpace(e.FluxoTelefoneWhatsapp) ? e.FluxoTelefoneWhatsapp : e.TelefoneWhatsapp;
    var html = new StringBuilder();
    html.AppendLine("<!doctype html><html><head><meta charset=\"utf-8\">");
    html.AppendLine("<style>");
    html.AppendLine("body{font-family:Arial,Helvetica,sans-serif;color:#111827;margin:34px;font-size:12px;line-height:1.35}");
    html.AppendLine("h1{font-size:20px;margin:0 0 6px 0;color:#111827}");
    html.AppendLine("p{margin:0 0 14px 0}");
    html.AppendLine("table{width:100%;border-collapse:collapse;margin-top:14px}");
    html.AppendLine("th,td{border:1px solid #d1d5db;padding:7px 9px;vertical-align:top}");
    html.AppendLine("th{width:34%;background:#f3f4f6;text-align:left;font-weight:700}");
    html.AppendLine(".section{margin-top:18px;font-size:15px;font-weight:700;color:#111827}");
    html.AppendLine(".note{margin-top:16px;color:#4b5563;font-size:11px}");
    html.AppendLine("</style></head><body>");
    html.AppendLine("<h1>Evidencia de aceite e envio por WhatsApp</h1>");
    html.AppendLine("<p>Esta pagina registra os dados capturados pelo fluxo WhatsApp vinculado ao comunicado.</p>");
    html.AppendLine("<div class=\"section\">Comunicado</div><table>");
    html.AppendLine(Row("Registro", H(e.RegistroId.ToString(CultureInfo.InvariantCulture))));
    html.AppendLine(Row("Codigo/hash", H(e.Codigo)));
    html.AppendLine(Row("Operadora", H(e.NomeOperadora)));
    html.AppendLine(Row("Empresa", H(e.NomeEmpresa)));
    html.AppendLine(Row("E-mail original", H(e.Email)));
    html.AppendLine(Row("Telefone WhatsApp", H(telefone)));
    html.AppendLine("</table>");
    html.AppendLine("<div class=\"section\">Aceite</div><table>");
    html.AppendLine(Row("Status do aceite", H(e.ConsentStatus)));
    html.AppendLine(Row("Etapa atual", H(e.Step)));
    html.AppendLine(Row("Texto recebido", H(e.LastInboundText)));
    html.AppendLine(Row("Data/hora do aceite", H(D(e.AcceptedAt))));
    html.AppendLine(Row("Mensagem recebida em", H(D(e.InboundAt))));
    html.AppendLine(Row("Provider ID da resposta", H(e.InboundProviderId ?? e.LastProviderId)));
    html.AppendLine("</table>");
    html.AppendLine("<div class=\"section\">Envios realizados</div><table>");
    html.AppendLine(Row("Solicitacao de aceite", $"{H(D(e.ConsentRequestedAt))}<br>Provider ID: {H(e.ConsentProviderId)}"));
    html.AppendLine(Row("Mensagem de privacidade", $"{H(D(e.PrivacySentAt))}<br>Provider ID: {H(e.PrivacyProviderId)}"));
    html.AppendLine(Row("Detalhes do comunicado", $"{H(D(e.DetailsSentAt))}<br>Provider ID: {H(e.DetailsProviderId)}"));
    html.AppendLine(Row("PDF da carta", $"{H(D(e.LetterSentAt))}<br>Provider ID: {H(e.LetterProviderId)}"));
    html.AppendLine("</table>");
    html.AppendLine("<p class=\"note\">Os dados acima foram obtidos das tabelas de fluxo e eventos WhatsApp do SendDoc.</p>");
    html.AppendLine("</body></html>");
    return html.ToString();
}

static byte[] BuildWhatsAppCertificateEvidencePdf(WhatsAppCertificateEvidence e)
{
    static string V(string? value) => string.IsNullOrWhiteSpace(value) ? "-" : value.Trim();
    static string D(DateTime? value) => value.HasValue ? value.Value.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.GetCultureInfo("pt-BR")) : "-";

    using var ms = new MemoryStream();
    using var writer = new iText.Kernel.Pdf.PdfWriter(ms);
    using var pdf = new iText.Kernel.Pdf.PdfDocument(writer);
    var pageSize = iText.Kernel.Geom.PageSize.A4;
    var navy = new iText.Kernel.Colors.DeviceRgb(25, 38, 71);
    var borderGray = new iText.Kernel.Colors.DeviceRgb(90, 90, 90);
    var font = iText.Kernel.Font.PdfFontFactory.CreateFont(iText.IO.Font.Constants.StandardFonts.HELVETICA);
    var bold = iText.Kernel.Font.PdfFontFactory.CreateFont(iText.IO.Font.Constants.StandardFonts.HELVETICA_BOLD);

    var page = pdf.AddNewPage(pageSize);
    var canvas = new iText.Kernel.Pdf.Canvas.PdfCanvas(page);

    DrawHeader(canvas, font, bold, navy, pageSize);
    DrawFooter(canvas, font, navy, pageSize);

    var y = 704f;
    DrawPill(canvas, bold, navy, borderGray, "Certificado de entrega por WhatsApp", 76, y, 236, 21, 11);
    y -= 44;

    DrawSection(canvas, bold, navy, borderGray, "Dados do Destinatario", 76, y);
    y -= 31;
    y = DrawRows(canvas, font, bold, navy, borderGray, 74, y, 448, 25, new[]
    {
        ("Operadora", V(e.NomeOperadora)),
        ("Empresa", V(e.NomeEmpresa)),
        ("E-mail original", V(e.Email)),
        ("Codigo/hash", V(e.Codigo))
    });

    y -= 29;
    DrawSection(canvas, bold, navy, borderGray, "Dados do Envio", 76, y);
    y -= 31;
    y = DrawRows(canvas, font, bold, navy, borderGray, 74, y, 448, 25, new[]
    {
        ("Telefone WhatsApp", V(!string.IsNullOrWhiteSpace(e.FluxoTelefoneWhatsapp) ? e.FluxoTelefoneWhatsapp : e.TelefoneWhatsapp)),
        ("Status do aceite", V(e.ConsentStatus)),
        ("Texto recebido", V(e.LastInboundText)),
        ("Data/hora do aceite", D(e.AcceptedAt)),
        ("Mensagem recebida em", D(e.InboundAt)),
        ("Provider ID da resposta", V(e.InboundProviderId ?? e.LastProviderId))
    });

    y -= 29;
    DrawSection(canvas, bold, navy, borderGray, "Provas de Envio", 76, y);
    y -= 31;
    _ = DrawRows(canvas, font, bold, navy, borderGray, 74, y, 448, 33, new[]
    {
        ("Solicitacao de aceite", $"{D(e.ConsentRequestedAt)}\nProvider ID: {V(e.ConsentProviderId)}"),
        ("Mensagem de privacidade", $"{D(e.PrivacySentAt)}\nProvider ID: {V(e.PrivacyProviderId)}"),
        ("Detalhes do comunicado", $"{D(e.DetailsSentAt)}\nProvider ID: {V(e.DetailsProviderId)}"),
        ("PDF da carta", $"{D(e.LetterSentAt)}\nProvider ID: {V(e.LetterProviderId)}")
    });

    pdf.Close();
    return ms.ToArray();

    static void DrawHeader(
        iText.Kernel.Pdf.Canvas.PdfCanvas canvas,
        iText.Kernel.Font.PdfFont font,
        iText.Kernel.Font.PdfFont bold,
        iText.Kernel.Colors.Color navy,
        iText.Kernel.Geom.PageSize pageSize)
    {
        DrawDottedGlobe(canvas, navy, 75, 786, 28);
        canvas.SetFillColor(navy).BeginText().SetFontAndSize(bold, 20).MoveText(122, 794).ShowText("GLOBAL PRINTER").EndText();
        canvas.SetFillColor(navy).BeginText().SetFontAndSize(font, 15).MoveText(123, 776).ShowText("SOLUTION").EndText();
    }

    static void DrawDottedGlobe(
        iText.Kernel.Pdf.Canvas.PdfCanvas canvas,
        iText.Kernel.Colors.Color navy,
        float cx,
        float cy,
        float radius)
    {
        canvas.SetFillColor(navy);
        var spacing = 6.0f;
        for (var row = -5; row <= 5; row++)
        {
            for (var col = -5; col <= 5; col++)
            {
                var x = col * spacing;
                var y = row * spacing;
                var dist = Math.Sqrt((x * x) + (y * y));
                if (dist > radius)
                    continue;

                var normalized = (float)(dist / radius);
                var size = 1.15f + (1.2f * (1f - normalized));
                var perspective = 0.7f + (0.4f * ((col + 5f) / 10f));
                canvas.Circle(cx + x + (row * 0.9f), cy + y, size * perspective).Fill();
            }
        }

    }

    static void DrawFooter(
        iText.Kernel.Pdf.Canvas.PdfCanvas canvas,
        iText.Kernel.Font.PdfFont font,
        iText.Kernel.Colors.Color navy,
        iText.Kernel.Geom.PageSize pageSize)
    {
        canvas.SetFillColor(navy).Rectangle(0, 0, pageSize.GetWidth(), 28).Fill();
        canvas.SetFillColor(iText.Kernel.Colors.ColorConstants.WHITE)
            .BeginText()
            .SetFontAndSize(font, 8)
            .MoveText(54, 11)
            .ShowText("Global Printer  -  R Jorge Acurcio, 419, Vila Uniao, Fortaleza, CE, CEP 60410-802, Brasil  -  +55 (85) 3046-6461")
            .EndText();
    }

    static void DrawPill(
        iText.Kernel.Pdf.Canvas.PdfCanvas canvas,
        iText.Kernel.Font.PdfFont bold,
        iText.Kernel.Colors.Color navy,
        iText.Kernel.Colors.Color border,
        string text,
        float x,
        float y,
        float w,
        float h,
        float fontSize)
    {
        canvas.SetStrokeColor(border).SetLineWidth(0.7f).RoundRectangle(x, y, w, h, 10).Stroke();
        canvas.SetFillColor(navy).BeginText().SetFontAndSize(bold, fontSize).MoveText(x + 8, y + 6).ShowText(text).EndText();
    }

    static void DrawSection(
        iText.Kernel.Pdf.Canvas.PdfCanvas canvas,
        iText.Kernel.Font.PdfFont bold,
        iText.Kernel.Colors.Color navy,
        iText.Kernel.Colors.Color border,
        string text,
        float x,
        float y)
    {
        DrawPill(canvas, bold, navy, border, text, x, y, 150, 20, 10);
    }

    static float DrawRows(
        iText.Kernel.Pdf.Canvas.PdfCanvas canvas,
        iText.Kernel.Font.PdfFont font,
        iText.Kernel.Font.PdfFont bold,
        iText.Kernel.Colors.Color navy,
        iText.Kernel.Colors.Color border,
        float x,
        float y,
        float w,
        float rowH,
        IEnumerable<(string Label, string Value)> rows)
    {
        var labelW = 182f;
        foreach (var row in rows)
        {
            canvas.SetStrokeColor(border).SetLineWidth(0.45f);
            canvas.Rectangle(x, y - rowH, labelW, rowH).Stroke();
            canvas.Rectangle(x + labelW, y - rowH, w - labelW, rowH).Stroke();
            DrawWrappedText(canvas, bold, navy, row.Label, x + 7, y - 10, labelW - 14, 9, 1);
            DrawWrappedText(canvas, font, iText.Kernel.Colors.ColorConstants.BLACK, row.Value, x + labelW + 6, y - 9, w - labelW - 12, 7.5f, 3);
            y -= rowH;
        }
        return y;
    }

    static void DrawWrappedText(
        iText.Kernel.Pdf.Canvas.PdfCanvas canvas,
        iText.Kernel.Font.PdfFont font,
        iText.Kernel.Colors.Color color,
        string text,
        float x,
        float y,
        float maxWidth,
        float fontSize,
        int maxLines)
    {
        var lines = WrapText(text, font, fontSize, maxWidth).Take(maxLines).ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            canvas.SetFillColor(color)
                .BeginText()
                .SetFontAndSize(font, fontSize)
                .MoveText(x, y - (i * (fontSize + 2)))
                .ShowText(lines[i])
                .EndText();
        }
    }

    static IEnumerable<string> WrapText(string text, iText.Kernel.Font.PdfFont font, float fontSize, float maxWidth)
    {
        foreach (var rawLine in (text ?? string.Empty).Replace("\r", "").Split('\n'))
        {
            var words = rawLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                yield return string.Empty;
                continue;
            }

            var current = string.Empty;
            foreach (var word in words)
            {
                var candidate = string.IsNullOrEmpty(current) ? word : current + " " + word;
                if (font.GetWidth(candidate, fontSize) <= maxWidth)
                {
                    current = candidate;
                    continue;
                }

                if (!string.IsNullOrEmpty(current))
                    yield return current;

                current = word;
            }

            if (!string.IsNullOrEmpty(current))
                yield return current;
        }
    }
}

static WhatsAppCertificateEvidence? MapWhatsAppCertificateEvidence(object? row)
{
    if (row is not IDictionary<string, object> values)
        return null;

    static object? Get(IDictionary<string, object> values, string key)
        => values.TryGetValue(key, out var value) && value is not DBNull ? value : null;

    static string? GetString(IDictionary<string, object> values, string key)
        => Get(values, key)?.ToString();

    static long GetLong(IDictionary<string, object> values, string key)
    {
        var value = Get(values, key);
        if (value is null) return 0;
        return Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    static DateTime? GetDate(IDictionary<string, object> values, string key)
    {
        var value = Get(values, key);
        if (value is null) return null;
        if (value is DateTime dt) return dt;
        return DateTime.TryParse(value.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;
    }

    return new WhatsAppCertificateEvidence
    {
        RegistroId = GetLong(values, "RegistroId"),
        Codigo = GetString(values, "Codigo"),
        NomeOperadora = GetString(values, "NomeOperadora"),
        NomeEmpresa = GetString(values, "NomeEmpresa"),
        Email = GetString(values, "Email"),
        TelefoneWhatsapp = GetString(values, "TelefoneWhatsapp"),
        FluxoTelefoneWhatsapp = GetString(values, "FluxoTelefoneWhatsapp"),
        ConsentStatus = GetString(values, "ConsentStatus"),
        Step = GetString(values, "Step"),
        LastInboundText = GetString(values, "LastInboundText"),
        LastProviderId = GetString(values, "LastProviderId"),
        AcceptedAt = GetDate(values, "AcceptedAt"),
        UpdatedAt = GetDate(values, "UpdatedAt"),
        ConsentRequestedAt = GetDate(values, "ConsentRequestedAt"),
        ConsentProviderId = GetString(values, "ConsentProviderId"),
        InboundAt = GetDate(values, "InboundAt"),
        InboundProviderId = GetString(values, "InboundProviderId"),
        PrivacySentAt = GetDate(values, "PrivacySentAt"),
        PrivacyProviderId = GetString(values, "PrivacyProviderId"),
        DetailsSentAt = GetDate(values, "DetailsSentAt"),
        DetailsProviderId = GetString(values, "DetailsProviderId"),
        LetterSentAt = GetDate(values, "LetterSentAt"),
        LetterProviderId = GetString(values, "LetterProviderId")
    };
}

static void LogWhatsAppCertificateEvidence(
    string stage,
    string codigo,
    object? row,
    WhatsAppCertificateEvidence? evidence,
    string? extra = null)
{
    try
    {
        var dir = @"C:\ENTRADA\LOG\WhatsAppCertificado";
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "certificado-whatsapp.log");
        var sb = new StringBuilder();
        sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        sb.Append(" | ");
        sb.Append(stage);
        sb.Append(" | codigo=");
        sb.Append(codigo);

        if (!string.IsNullOrWhiteSpace(extra))
        {
            sb.Append(" | ");
            sb.Append(extra);
        }

        if (row is IDictionary<string, object> values)
        {
            sb.Append(" | rowKeys=");
            sb.Append(string.Join(",", values.Keys));
            sb.Append(" | rowValues=");
            sb.Append(string.Join("; ", values.Select(kv => $"{kv.Key}={FormatLogValue(kv.Value)}")));
        }
        else
        {
            sb.Append(" | row=");
            sb.Append(row is null ? "null" : row.GetType().FullName);
        }

        if (evidence is not null)
        {
            sb.Append(" | evidence=");
            sb.Append($"RegistroId={evidence.RegistroId}; ");
            sb.Append($"Codigo={FormatLogValue(evidence.Codigo)}; ");
            sb.Append($"NomeOperadora={FormatLogValue(evidence.NomeOperadora)}; ");
            sb.Append($"NomeEmpresa={FormatLogValue(evidence.NomeEmpresa)}; ");
            sb.Append($"Email={FormatLogValue(evidence.Email)}; ");
            sb.Append($"Telefone={FormatLogValue(evidence.TelefoneWhatsapp)}; ");
            sb.Append($"FluxoTelefone={FormatLogValue(evidence.FluxoTelefoneWhatsapp)}; ");
            sb.Append($"ConsentStatus={FormatLogValue(evidence.ConsentStatus)}; ");
            sb.Append($"Step={FormatLogValue(evidence.Step)}; ");
            sb.Append($"LastInboundText={FormatLogValue(evidence.LastInboundText)}; ");
            sb.Append($"AcceptedAt={FormatLogValue(evidence.AcceptedAt)}; ");
            sb.Append($"ConsentProviderId={FormatLogValue(evidence.ConsentProviderId)}; ");
            sb.Append($"InboundProviderId={FormatLogValue(evidence.InboundProviderId)}; ");
            sb.Append($"PrivacyProviderId={FormatLogValue(evidence.PrivacyProviderId)}; ");
            sb.Append($"DetailsProviderId={FormatLogValue(evidence.DetailsProviderId)}; ");
            sb.Append($"LetterProviderId={FormatLogValue(evidence.LetterProviderId)}");
        }

        File.AppendAllText(path, sb.ToString() + Environment.NewLine, Encoding.UTF8);
    }
    catch
    {
        // Diagnostico apenas; nunca deve impedir a geracao do certificado.
    }

    static string FormatLogValue(object? value)
    {
        if (value is null || value is DBNull) return "null";
        if (value is DateTime dt) return dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var text = value.ToString() ?? string.Empty;
        text = text.Replace("\r", "\\r").Replace("\n", "\\n");
        return text.Length > 300 ? text[..300] + "..." : text;
    }
}

static void CopyMainCertificateDebugText(IWebHostEnvironment env, string codigo)
{
    try
    {
        var logDir = @"C:\ENTRADA\LOG\WhatsAppCertificado";
        Directory.CreateDirectory(logDir);

        var webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
        var source = Path.Combine(webRoot, "resources", "cert", "debug_cert.txt");
        var target = Path.Combine(logDir, $"{SanitizeFileName(codigo)}_certificado_principal.txt");

        if (File.Exists(source))
        {
            File.Copy(source, target, overwrite: true);
            File.AppendAllText(
                Path.Combine(logDir, "certificado-whatsapp.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | main-txt-copied | codigo={codigo} | source={source} | target={target}{Environment.NewLine}",
                Encoding.UTF8);
        }
        else
        {
            File.WriteAllText(
                target,
                $"Arquivo debug_cert.txt nao encontrado.{Environment.NewLine}Esperado em: {source}{Environment.NewLine}",
                Encoding.UTF8);
            File.AppendAllText(
                Path.Combine(logDir, "certificado-whatsapp.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | main-txt-missing | codigo={codigo} | source={source} | target={target}{Environment.NewLine}",
                Encoding.UTF8);
        }
    }
    catch
    {
        // Diagnostico apenas; nao deve impedir o certificado.
    }
}

static void WriteWhatsAppCertificatePageDebugText(string codigo, WhatsAppCertificateEvidence e)
{
    try
    {
        static string D(DateTime? value) => value.HasValue
            ? value.Value.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.GetCultureInfo("pt-BR"))
            : "-";
        static string V(string? value) => string.IsNullOrWhiteSpace(value) ? "-" : value.Trim();

        var logDir = @"C:\ENTRADA\LOG\WhatsAppCertificado";
        Directory.CreateDirectory(logDir);
        var target = Path.Combine(logDir, $"{SanitizeFileName(codigo)}_pagina_whatsapp.txt");

        var sb = new StringBuilder();
        sb.AppendLine("Certificado de entrega por WhatsApp");
        sb.AppendLine();
        sb.AppendLine("[Dados do Destinatario]");
        sb.AppendLine($"Operadora: {V(e.NomeOperadora)}");
        sb.AppendLine($"Empresa: {V(e.NomeEmpresa)}");
        sb.AppendLine($"E-mail original: {V(e.Email)}");
        sb.AppendLine($"Codigo/hash: {V(e.Codigo)}");
        sb.AppendLine();
        sb.AppendLine("[Dados do Envio]");
        sb.AppendLine($"Telefone WhatsApp: {V(!string.IsNullOrWhiteSpace(e.FluxoTelefoneWhatsapp) ? e.FluxoTelefoneWhatsapp : e.TelefoneWhatsapp)}");
        sb.AppendLine($"Status do aceite: {V(e.ConsentStatus)}");
        sb.AppendLine($"Texto recebido: {V(e.LastInboundText)}");
        sb.AppendLine($"Data/hora do aceite: {D(e.AcceptedAt)}");
        sb.AppendLine($"Mensagem recebida em: {D(e.InboundAt)}");
        sb.AppendLine($"Provider ID da resposta: {V(e.InboundProviderId ?? e.LastProviderId)}");
        sb.AppendLine();
        sb.AppendLine("[Provas de Envio]");
        sb.AppendLine($"Solicitacao de aceite: {D(e.ConsentRequestedAt)}");
        sb.AppendLine($"Provider ID: {V(e.ConsentProviderId)}");
        sb.AppendLine($"Mensagem de privacidade: {D(e.PrivacySentAt)}");
        sb.AppendLine($"Provider ID: {V(e.PrivacyProviderId)}");
        sb.AppendLine($"Detalhes do comunicado: {D(e.DetailsSentAt)}");
        sb.AppendLine($"Provider ID: {V(e.DetailsProviderId)}");
        sb.AppendLine($"PDF da carta: {D(e.LetterSentAt)}");
        sb.AppendLine($"Provider ID: {V(e.LetterProviderId)}");

        File.WriteAllText(target, sb.ToString(), Encoding.UTF8);
        File.AppendAllText(
            Path.Combine(logDir, "certificado-whatsapp.log"),
            $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | whatsapp-page-txt-written | codigo={codigo} | target={target}{Environment.NewLine}",
            Encoding.UTF8);
    }
    catch
    {
        // Diagnostico apenas; nao deve impedir o certificado.
    }
}

static string SanitizeFileName(string value)
{
    var invalid = Path.GetInvalidFileNameChars();
    var chars = (value ?? string.Empty).Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
    var sanitized = new string(chars).Trim();
    return string.IsNullOrWhiteSpace(sanitized) ? "sem_codigo" : sanitized;
}

static byte[] TryInsertPdfBeforeLastPage(byte[] basePdf, string insertPdfPath)
{
    try
    {
        using var baseStream = new MemoryStream(basePdf);
        using var baseDoc = new PdfDocument(new PdfReader(baseStream));
        using var insertDoc = new PdfDocument(new PdfReader(insertPdfPath));
        if (insertDoc.GetNumberOfPages() < 1)
            return basePdf;

        using var outStream = new MemoryStream();
        using (var outDoc = new PdfDocument(new PdfWriter(outStream)))
        {
            var basePages = baseDoc.GetNumberOfPages();
            if (basePages > 1)
                baseDoc.CopyPagesTo(1, basePages - 1, outDoc);

            insertDoc.CopyPagesTo(1, insertDoc.GetNumberOfPages(), outDoc);

            if (basePages >= 1)
                baseDoc.CopyPagesTo(basePages, basePages, outDoc);
        }

        return outStream.ToArray();
    }
    catch
    {
        return basePdf;
    }
}

static byte[] TryInsertPdfBytesBeforeLastPage(byte[] basePdf, byte[] insertPdf)
{
    try
    {
        using var baseStream = new MemoryStream(basePdf);
        using var insertStream = new MemoryStream(insertPdf);
        using var baseDoc = new PdfDocument(new PdfReader(baseStream));
        using var insertDoc = new PdfDocument(new PdfReader(insertStream));
        if (insertDoc.GetNumberOfPages() < 1)
            return basePdf;

        using var outStream = new MemoryStream();
        using (var outDoc = new PdfDocument(new PdfWriter(outStream)))
        {
            var basePages = baseDoc.GetNumberOfPages();
            if (basePages > 1)
                baseDoc.CopyPagesTo(1, basePages - 1, outDoc);

            insertDoc.CopyPagesTo(1, insertDoc.GetNumberOfPages(), outDoc);

            if (basePages >= 1)
                baseDoc.CopyPagesTo(basePages, basePages, outDoc);
        }

        return outStream.ToArray();
    }
    catch
    {
        return basePdf;
    }
}

app.Run();

record WeatherForecast(DateOnly Date, int TemperatureC, string? Summary)
{
    public int TemperatureF => 32 + (int)(TemperatureC / 0.5556);
}

record LoginRequest(string User, string Password);
record EsqueciSenhaRequest(string Email);
record ForgotPasswordRequest(string Email);
record NotificacaoCertificadoEmailRequest(string Notif, string Email, string? Subject, string? Body);
record ResetPasswordRequest(string Email, string Code, string NewPassword);
record ChangePasswordRequest(string OldPassword, string NewPassword);
record VerifyResetCodeRequest(string Email, string Code);
record WhatsAppSendRequest(string To, string Body, string? EmailXIdMessage, string? ReferenceId, string? MediaUrl, string? StatusCallbackUrl);
record WhatsAppTemplateSendRequest(string To, string ContentSid, string? ContentVariables, string? EmailXIdMessage, string? ReferenceId, string? StatusCallbackUrl);
record WhatsAppFallbackRequest(string To, string? Body, string? EmailXIdMessage, string? ReferenceId, string? MediaUrl, string? StatusCallbackUrl);
record WhatsAppPhoneUpdateRequest(string? Telefone);
record ComunicadoEspecialWhatsAppSendRequest(string? Telefone, string? Body);

class WhatsAppCertificateEvidence
{
    public long RegistroId { get; set; }
    public string? Codigo { get; set; }
    public string? NomeOperadora { get; set; }
    public string? NomeEmpresa { get; set; }
    public string? Email { get; set; }
    public string? TelefoneWhatsapp { get; set; }
    public string? FluxoTelefoneWhatsapp { get; set; }
    public string? ConsentStatus { get; set; }
    public string? Step { get; set; }
    public string? LastInboundText { get; set; }
    public string? LastProviderId { get; set; }
    public DateTime? AcceptedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public DateTime? ConsentRequestedAt { get; set; }
    public string? ConsentProviderId { get; set; }
    public DateTime? InboundAt { get; set; }
    public string? InboundProviderId { get; set; }
    public DateTime? PrivacySentAt { get; set; }
    public string? PrivacyProviderId { get; set; }
    public DateTime? DetailsSentAt { get; set; }
    public string? DetailsProviderId { get; set; }
    public DateTime? LetterSentAt { get; set; }
    public string? LetterProviderId { get; set; }
}




















