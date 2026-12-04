using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace SendDoc.Api.Services.Expedicao;

public sealed class CorreiosArResultado
{
    public string Faixa { get; init; } = "";
    public string Status { get; init; } = "";
    public string? MotivoDevolucao { get; init; }
    public string? Situacao { get; init; }
    public bool DevolucaoLida { get; init; }
    public string? ImagemBlob { get; init; }
    public DateTime? DataEvento { get; init; }
}

public static class CorreiosSgdConsulta
{
    private const string LoginUrl =
        "https://auth.correios.com.br/login?service=https%3A%2F%2Fsgd.correios.com.br%2Fcore%2Fseguranca%2Fservice.php";
    private const string BuscaUrl =
        "https://sgd.correios.com.br/app/objeto/objetos/index.php";
    private const string ImagemUrl =
        "https://sgd.correios.com.br/app/objeto/objetos/verArDigital.php?hdnCodObjeto=";
    private const string DadosUrl =
        "https://sgd.correios.com.br/app/objeto/objetos/retornaDadosObjeto.php?tipoObjeto=A&codObjeto=";

    private static readonly Regex ExecutionRx = new(
        "name=\"execution\"\\s+value=\"([^\"]+)\"",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LinhaRx = new(
        "data-titulo=\"C.digo do Objeto\"[^>]*>\\s*(?<cod>[A-Za-z]{2}\\d{9}[A-Za-z]{2})\\s*</td>\\s*<td[^>]*>\\s*(?<mot>.*?)\\s*</td>\\s*<td[^>]*>\\s*(?<dest>.*?)\\s*</td>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    public static async Task<IReadOnlyList<CorreiosArResultado>> ConsultarAsync(
        IConfiguration cfg,
        IReadOnlyList<(string Faixa, bool Hapvida)> itens,
        CancellationToken ct)
    {
        var hapvida = itens.Where(x => x.Hapvida).Select(x => x.Faixa).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var outras = itens.Where(x => !x.Hapvida).Select(x => x.Faixa).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var saida = new List<CorreiosArResultado>();
        if (hapvida.Count > 0)
        {
            saida.AddRange(CorreiosCwsConsulta.Configurada(cfg)
                ? await CorreiosCwsConsulta.ConsultarAsync(cfg, hapvida, ct)
                : await ConsultarContaAsync(cfg, true, hapvida, ct));
        }
        if (outras.Count > 0)
            saida.AddRange(await ConsultarContaAsync(cfg, false, outras, ct));
        return saida;
    }

    private static async Task<IReadOnlyList<CorreiosArResultado>> ConsultarContaAsync(
        IConfiguration cfg,
        bool hapvida,
        IReadOnlyList<string> faixas,
        CancellationToken ct)
    {
        var usuario = cfg[hapvida ? "CorreiosSgd:HapvidaUsuario" : "CorreiosSgd:OutrasUsuario"];
        var senha = cfg[hapvida ? "CorreiosSgd:HapvidaSenha" : "CorreiosSgd:OutrasSenha"];
        if (string.IsNullOrWhiteSpace(usuario) || string.IsNullOrWhiteSpace(senha))
            throw new InvalidOperationException(hapvida
                ? "Login dos Correios da Hapvida nao configurado."
                : "Login dos Correios das outras operadoras nao configurado.");

        var cookies = new CookieContainer();
        using var handler = new HttpClientHandler
        {
            CookieContainer = cookies,
            UseCookies = true,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");

        await EntrarAsync(http, usuario, senha, ct);
        var porFaixa = await BuscarAsync(http, faixas, ct);
        var saida = new List<CorreiosArResultado>();
        foreach (var faixa in faixas)
        {
            if (!porFaixa.TryGetValue(faixa, out var status) || string.IsNullOrWhiteSpace(status))
                status = "Não localizado";

            string? blob = null;
            string? motivoDevolucao = null;
            string? situacao = null;
            var devolucaoLida = false;
            if (!NaoPertence(status))
            {
                var dados = await LerDadosAsync(http, faixa, ct);
                if (dados.Leu)
                {
                    if (!string.IsNullOrWhiteSpace(dados.Baixa))
                        status = dados.Baixa;
                    motivoDevolucao = string.IsNullOrWhiteSpace(dados.Devolucao) ? null : dados.Devolucao.Trim();
                    situacao = string.IsNullOrWhiteSpace(dados.Situacao) ? null : dados.Situacao.Trim();
                    devolucaoLida = true;
                }

                var imagem = await BaixarImagemAsync(http, faixa, ct);
                if (imagem is not null)
                    blob = await GravarBlobAsync(cfg, faixa, imagem, ct);
            }
            else
            {
                devolucaoLida = true;
            }

            saida.Add(new CorreiosArResultado
            {
                Faixa = faixa,
                Status = status,
                MotivoDevolucao = motivoDevolucao,
                Situacao = situacao,
                DevolucaoLida = devolucaoLida,
                ImagemBlob = blob
            });
        }

        return saida;
    }

    private static async Task EntrarAsync(HttpClient http, string usuario, string senha, CancellationToken ct)
    {
        using var pagina = await http.GetAsync(LoginUrl, ct);
        var html = await pagina.Content.ReadAsStringAsync(ct);
        var execution = ExecutionRx.Match(html);
        if (!execution.Success)
            throw new InvalidOperationException("Pagina de login dos Correios sem token de sessao.");

        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = usuario,
            ["password"] = senha,
            ["execution"] = execution.Groups[1].Value,
            ["_eventId"] = "submit",
            ["geolocation"] = ""
        });
        using var resp = await http.PostAsync(LoginUrl, body, ct);
        var depois = await resp.Content.ReadAsStringAsync(ct);
        if (depois.Contains("inválidos", StringComparison.OrdinalIgnoreCase)
            || depois.Contains("invalidos", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Correios recusou o usuario ou a senha.");
        if (depois.Contains("recuperar login", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Login no SGD dos Correios nao concluiu.");

        using var formulario = await http.GetAsync(BuscaUrl, ct);
        var busca = await formulario.Content.ReadAsStringAsync(ct);
        if (!busca.Contains("txtAreaObjetos", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Login no SGD dos Correios nao concluiu.");
    }

    private static async Task<Dictionary<string, string>> BuscarAsync(
        HttpClient http,
        IReadOnlyList<string> faixas,
        CancellationToken ct)
    {
        var lista = string.Join(";", faixas);
        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["hdnTipoObjeto"] = "",
            ["hdnCodbjeto"] = "",
            ["hdnCodVariosObjetos"] = lista,
            ["txtCodObjeto"] = "",
            ["cmbCriterio1"] = "",
            ["txtCriterio1"] = "",
            ["cmbCriterio2"] = "",
            ["txtCriterio2"] = "",
            ["cmbCriterio3"] = "",
            ["txtCriterio3"] = "",
            ["cmbCriterio4"] = "",
            ["txtCriterio4"] = "",
            ["txtAreaObjetos"] = lista,
            ["chkConsultarVariosObjetos"] = "D"
        });
        using var resp = await http.PostAsync(BuscaUrl, body, ct);
        var html = await resp.Content.ReadAsStringAsync(ct);
        var mapa = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in LinhaRx.Matches(html))
        {
            var cod = match.Groups["cod"].Value.Trim().ToUpperInvariant();
            var motivo = Limpar(match.Groups["mot"].Value);
            var destino = Limpar(match.Groups["dest"].Value);
            var status = NaoPertence(destino) || NaoPertence(motivo)
                ? "Objeto não pertence ao CNPJ consultado"
                : (string.IsNullOrWhiteSpace(motivo) ? "Sem baixa" : motivo);
            mapa[cod] = status;
        }

        return mapa;
    }

    private static async Task<(bool Leu, string? Baixa, string? Devolucao, string? Situacao)> LerDadosAsync(
        HttpClient http,
        string faixa,
        CancellationToken ct)
    {
        using var resp = await http.GetAsync(DadosUrl + Uri.EscapeDataString(faixa), ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(body))
            return (false, null, null, null);

        string html;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("resultado", out var resultado))
                return (false, null, null, null);
            html = resultado.GetString() ?? "";
        }
        catch (System.Text.Json.JsonException)
        {
            html = body;
        }

        if (string.IsNullOrWhiteSpace(html))
            return (false, null, null, null);

        var situacao = Campo(html, "Situacao") ?? Campo(html, "Situação");
        return (true, Campo(html, "Motivo de baixa"), Campo(html, "Motivo devolucao"), situacao);
    }

    private static readonly Regex CampoRx = new(
        "(?<rotulo>Motivo de baixa|Motivo devolucao|Situacao|Situação)</td>\\s*<td>\\s*:?\\s*</td>\\s*<td>(?<v>.*?)</td>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static string? Campo(string html, string rotulo)
    {
        foreach (Match match in CampoRx.Matches(html))
        {
            if (!match.Groups["rotulo"].Value.Equals(rotulo, StringComparison.OrdinalIgnoreCase))
                continue;
            var texto = Limpar(match.Groups["v"].Value);
            return string.IsNullOrWhiteSpace(texto) ? null : texto;
        }

        return null;
    }

    private static async Task<byte[]?> BaixarImagemAsync(HttpClient http, string faixa, CancellationToken ct)
    {
        using var resp = await http.GetAsync(ImagemUrl + Uri.EscapeDataString(faixa), ct);
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length < 3 || bytes[0] != 0xFF || bytes[1] != 0xD8 || bytes[2] != 0xFF)
            return null;
        return bytes;
    }

    internal static async Task<string> GravarBlobAsync(IConfiguration cfg, string faixa, byte[] jpeg, CancellationToken ct)
    {
        var conn = cfg["AzureStorage:ConnectionString"];
        var container = cfg["AzureStorage:Container"];
        if (string.IsNullOrWhiteSpace(conn) || string.IsNullOrWhiteSpace(container))
            throw new InvalidOperationException("Azure Storage nao configurado.");

        var path = "EXPEDICAO/AR/" + faixa.ToUpperInvariant() + ".jpg";
        var blob = new BlobContainerClient(conn, container).GetBlobClient(path);
        await blob.UploadAsync(new BinaryData(jpeg), new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders { ContentType = "image/jpeg" }
        }, ct);
        return path;
    }

    private static bool NaoPertence(string texto)
    {
        var normal = texto.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normal.Length);
        foreach (var ch in normal)
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.NonSpacingMark)
                sb.Append(ch);
        }

        return sb.ToString().Contains("NAO PERTENCE", StringComparison.OrdinalIgnoreCase);
    }

    private static string Limpar(string html)
    {
        var semTag = Regex.Replace(html, "<[^>]+>", " ");
        var texto = WebUtility.HtmlDecode(semTag).Replace('\u00A0', ' ');
        return Regex.Replace(texto, "\\s+", " ").Trim();
    }
}
