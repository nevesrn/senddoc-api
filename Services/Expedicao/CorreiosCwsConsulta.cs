using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace SendDoc.Api.Services.Expedicao;

public sealed class CorreiosRetornoArquivo
{
    public string Faixa { get; init; } = "";
    public string Status { get; init; } = "";
    public string? MotivoDevolucao { get; init; }
    public DateTime? DataEvento { get; init; }
    public byte[]? Jpeg { get; init; }
}

public static class CorreiosCwsConsulta
{
    private const string BaseUrl = "https://api.correios.com.br";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(2) };
    private static readonly SemaphoreSlim TokenGate = new(1, 1);
    private static string? _token;
    private static DateTimeOffset _tokenExpira;

    public static bool Configurada(IConfiguration cfg)
    {
        return !string.IsNullOrWhiteSpace(cfg["CorreiosSgd:HapvidaApiUsuario"])
            && !string.IsNullOrWhiteSpace(cfg["CorreiosSgd:HapvidaApiChave"])
            && !string.IsNullOrWhiteSpace(cfg["CorreiosSgd:HapvidaContrato"]);
    }

    public static async Task<IReadOnlyList<CorreiosArResultado>> ConsultarAsync(
        IConfiguration cfg,
        IReadOnlyList<string> faixas,
        CancellationToken ct)
    {
        var usuario = cfg["CorreiosSgd:HapvidaApiUsuario"]?.Trim() ?? "";
        var chave = cfg["CorreiosSgd:HapvidaApiChave"]?.Trim() ?? "";
        var contrato = new string((cfg["CorreiosSgd:HapvidaContrato"] ?? "").Where(char.IsDigit).ToArray());
        if (usuario.Length == 0 || chave.Length == 0 || contrato.Length == 0)
            throw new InvalidOperationException("API dos Correios da Hapvida nao configurada.");

        var token = await TokenAsync(usuario, chave, contrato, ct);
        var saida = new List<CorreiosArResultado>();
        var comImagem = new List<CorreiosArResultado>();
        foreach (var faixa in faixas.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var codigo = faixa.Trim().ToUpperInvariant();
            CorreiosArResultado resultado;
            try
            {
                resultado = await ConsultarObjetoAsync(token, codigo, ct);
            }
            catch (InvalidOperationException ex) when (ex.Message.StartsWith("Consulta de AR", StringComparison.Ordinal))
            {
                continue;
            }

            saida.Add(resultado);
            if (resultado.Status is "Entregue" or "Devolvido ao Remetente" or "Destruído" or "Objeto Extraviado")
                comImagem.Add(resultado);
        }

        for (var i = 0; i < comImagem.Count; i += 10)
        {
            var lote = comImagem.Skip(i).Take(10).ToList();
            var imagens = await BaixarImagensAsync(token, lote.Select(x => x.Faixa).ToList(), ct);
            foreach (var item in lote)
            {
                if (!imagens.TryGetValue(item.Faixa, out var jpeg) || jpeg is null)
                    continue;
                var blob = await CorreiosSgdConsulta.GravarBlobAsync(cfg, item.Faixa, jpeg, ct);
                var indice = saida.FindIndex(x => x.Faixa.Equals(item.Faixa, StringComparison.OrdinalIgnoreCase));
                if (indice < 0)
                    continue;
                var atual = saida[indice];
                saida[indice] = new CorreiosArResultado
                {
                    Faixa = atual.Faixa,
                    Status = atual.Status,
                    MotivoDevolucao = atual.MotivoDevolucao,
                    Situacao = DescricaoRecente(atual.Situacao, atual.Status),
                    DevolucaoLida = true,
                    ImagemBlob = blob
                };
            }
        }

        return saida;
    }

    private static string? DescricaoRecente(string? situacao, string status)
    {
        if (situacao is "Objeto entregue e Aguardando imagem" or "Objeto devolvido e Aguardando imagem")
            return status == "Entregue" ? "Objeto entregue" : status;
        return situacao;
    }

    private static async Task<CorreiosArResultado> ConsultarObjetoAsync(string token, string faixa, CancellationToken ct)
    {
        var url = BaseUrl + "/srorastro/v1/objetos/" + Uri.EscapeDataString(faixa) + "?resultado=T";
        using var doc = await GetJsonAsync(url, token, ct);
        if (doc is null)
        {
            return new CorreiosArResultado
            {
                Faixa = faixa,
                Status = "Não localizado",
                DevolucaoLida = false
            };
        }

        var raiz = doc.RootElement;
        if (!raiz.TryGetProperty("objetos", out var objetos) || objetos.GetArrayLength() == 0)
        {
            return new CorreiosArResultado
            {
                Faixa = faixa,
                Status = "Não localizado",
                DevolucaoLida = true
            };
        }

        var objeto = objetos[0];
        var mensagem = Texto(objeto, "mensagem");
        if (NaoPertence(mensagem))
        {
            return new CorreiosArResultado
            {
                Faixa = faixa,
                Status = "Objeto não pertence ao CNPJ consultado",
                Situacao = Clip(mensagem, 80),
                DevolucaoLida = true
            };
        }

        if (!objeto.TryGetProperty("eventos", out var eventos) || eventos.ValueKind != JsonValueKind.Array || eventos.GetArrayLength() == 0)
        {
            return new CorreiosArResultado
            {
                Faixa = faixa,
                Status = string.IsNullOrWhiteSpace(mensagem) ? "Não localizado" : "Sem baixa",
                Situacao = Clip(mensagem, 80),
                DevolucaoLida = true
            };
        }

        var recente = EventoMaisRecente(eventos);
        var descricao = Texto(recente, "descricao");
        var status = StatusDe(descricao);
        var motivo = MotivoDe(eventos);
        var situacao = status switch
        {
            "Entregue" => "Objeto entregue e Aguardando imagem",
            "Devolvido ao Remetente" or "Destruído" => "Objeto devolvido e Aguardando imagem",
            _ => Clip(descricao, 80)
        };

        return new CorreiosArResultado
        {
            Faixa = faixa,
            Status = status,
            MotivoDevolucao = motivo,
            Situacao = situacao,
            DevolucaoLida = true,
            DataEvento = Data(recente)
        };
    }

    public static async Task<IReadOnlyList<CorreiosRetornoArquivo>> ConsultarArquivosAsync(
        IConfiguration cfg,
        IReadOnlyList<string> faixas,
        CancellationToken ct)
    {
        var usuario = cfg["CorreiosSgd:HapvidaApiUsuario"]?.Trim() ?? "";
        var chave = cfg["CorreiosSgd:HapvidaApiChave"]?.Trim() ?? "";
        var contrato = new string((cfg["CorreiosSgd:HapvidaContrato"] ?? "").Where(char.IsDigit).ToArray());
        if (usuario.Length == 0 || chave.Length == 0 || contrato.Length == 0)
            throw new InvalidOperationException("API dos Correios da Hapvida nao configurada.");

        var token = await TokenAsync(usuario, chave, contrato, ct);
        var lidos = new List<CorreiosArResultado>();
        foreach (var faixa in faixas.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                lidos.Add(await ConsultarObjetoAsync(token, faixa.Trim().ToUpperInvariant(), ct));
            }
            catch (InvalidOperationException ex) when (ex.Message.StartsWith("Consulta de AR", StringComparison.Ordinal))
            {
            }
        }

        var imagens = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var finais = lidos.Where(x => x.Status is "Entregue" or "Devolvido ao Remetente" or "Destruído" or "Objeto Extraviado").ToList();
        for (var i = 0; i < finais.Count; i += 10)
        {
            var lote = finais.Skip(i).Take(10).Select(x => x.Faixa).ToList();
            foreach (var par in await BaixarImagensAsync(token, lote, ct))
                imagens[par.Key] = par.Value;
        }

        return lidos.Select(item => new CorreiosRetornoArquivo
        {
            Faixa = item.Faixa,
            Status = item.Status == "Destruído" ? "Devolvido" : item.Status,
            MotivoDevolucao = item.MotivoDevolucao,
            DataEvento = item.DataEvento,
            Jpeg = imagens.TryGetValue(item.Faixa, out var jpeg) ? jpeg : null
        }).ToList();
    }

    private static async Task<Dictionary<string, byte[]>> BaixarImagensAsync(
        string token,
        IReadOnlyList<string> faixas,
        CancellationToken ct)
    {
        var mapa = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (faixas.Count == 0)
            return mapa;

        var url = BaseUrl + "/srorastro/v1/ar-digital?objetos=" + string.Join(",", faixas.Select(Uri.EscapeDataString));
        using var doc = await GetJsonAsync(url, token, ct);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Array)
            return mapa;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var faixa = Texto(item, "objeto").ToUpperInvariant();
            if (faixa.Length != 13)
                continue;
            var resultado = item.TryGetProperty("resultadoProcessamento", out var proc) ? proc : default;
            var sucesso = resultado.ValueKind == JsonValueKind.Object
                && resultado.TryGetProperty("sucesso", out var ok)
                && ok.ValueKind == JsonValueKind.True;
            if (!sucesso)
                continue;
            var base64 = Texto(item, "imagemBase64");
            if (base64.Length == 0)
                continue;
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(base64.Replace("\r", "").Replace("\n", "").Replace(" ", ""));
            }
            catch (FormatException)
            {
                continue;
            }

            var jpeg = ParaJpeg(bytes);
            if (jpeg is not null)
                mapa[faixa] = jpeg;
        }

        return mapa;
    }

    private static byte[]? ParaJpeg(byte[] origem)
    {
        if (origem.Length >= 3 && origem[0] == 0xFF && origem[1] == 0xD8 && origem[2] == 0xFF)
            return origem;

        try
        {
            using var entrada = new MemoryStream(origem, writable: false);
            using var imagem = Image.FromStream(entrada, false, false);
            using var bitmap = new Bitmap(imagem.Width, imagem.Height, PixelFormat.Format24bppRgb);
            using (var grafico = Graphics.FromImage(bitmap))
                grafico.DrawImage(imagem, 0, 0, imagem.Width, imagem.Height);
            using var saida = new MemoryStream();
            var codec = ImageCodecInfo.GetImageEncoders().First(x => x.FormatID == ImageFormat.Jpeg.Guid);
            using var parametros = new EncoderParameters(1);
            parametros.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 85L);
            bitmap.Save(saida, codec, parametros);
            return saida.ToArray();
        }
        catch (Exception ex) when (ex is ArgumentException or ExternalException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<string> TokenAsync(string usuario, string chave, string contrato, CancellationToken ct)
    {
        if (_token is not null && DateTimeOffset.UtcNow < _tokenExpira)
            return _token;

        await TokenGate.WaitAsync(ct);
        try
        {
            if (_token is not null && DateTimeOffset.UtcNow < _tokenExpira)
                return _token;

            using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/token/v1/autentica/contrato");
            var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes(usuario + ":" + chave));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            req.Headers.Accept.ParseAdd("application/json");
            req.Content = new StringContent("{\"numero\":\"" + contrato + "\"}", Encoding.UTF8, "application/json");
            using var resp = await Http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException("Correios nao emitiu o token da Hapvida (" + (int)resp.StatusCode + ").");

            using var doc = JsonDocument.Parse(body);
            var token = Texto(doc.RootElement, "token");
            if (token.Length == 0)
                throw new InvalidOperationException("Correios nao emitiu o token da Hapvida.");

            _token = token;
            _tokenExpira = Expiracao(doc.RootElement);
            return token;
        }
        finally
        {
            TokenGate.Release();
        }
    }

    private static DateTimeOffset Expiracao(JsonElement raiz)
    {
        var texto = Texto(raiz, "expiraEm");
        var zona = Texto(raiz, "zoneOffset");
        if (DateTime.TryParse(texto, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
            && TimeSpan.TryParse(zona, CultureInfo.InvariantCulture, out var offset))
            return new DateTimeOffset(local, offset).AddMinutes(-10);

        return DateTimeOffset.UtcNow.AddHours(12);
    }

    private static async Task<JsonDocument?> GetJsonAsync(string url, string token, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.ParseAdd("application/json");
        using var resp = await Http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            _token = null;
            _tokenExpira = DateTimeOffset.MinValue;
            throw new InvalidOperationException("Token da API dos Correios expirou.");
        }

        if (resp.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException("Consulta de AR da Hapvida respondeu " + (int)resp.StatusCode + ".");
        if (string.IsNullOrWhiteSpace(body))
            return null;
        return JsonDocument.Parse(body);
    }

    private static JsonElement EventoMaisRecente(JsonElement eventos)
    {
        var melhor = eventos[0];
        var melhorData = Data(melhor);
        foreach (var evento in eventos.EnumerateArray())
        {
            var quando = Data(evento);
            if (quando > melhorData)
            {
                melhor = evento;
                melhorData = quando;
            }
        }

        return melhor;
    }

    private static DateTime Data(JsonElement evento)
    {
        return DateTime.TryParse(Texto(evento, "dtHrCriado"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var data)
            ? data
            : DateTime.MinValue;
    }

    private static string StatusDe(string descricao)
    {
        var texto = Normalizar(descricao);
        if (texto.Contains("destru", StringComparison.Ordinal))
            return "Destruído";
        if (texto.Contains("extraviad", StringComparison.Ordinal))
            return "Objeto Extraviado";
        if (texto.Contains("nao entregue", StringComparison.Ordinal)
            || texto.Contains("devolvid", StringComparison.Ordinal)
            || texto.Contains("remetente", StringComparison.Ordinal))
            return "Devolvido ao Remetente";
        if (texto.Contains("entregue ao destinat", StringComparison.Ordinal))
            return "Entregue";
        if (texto.Contains("saiu para entrega", StringComparison.Ordinal)
            || texto.Contains("postado", StringComparison.Ordinal)
            || texto.Contains("encaminhado", StringComparison.Ordinal)
            || texto.Contains("transito", StringComparison.Ordinal)
            || texto.Contains("triagem", StringComparison.Ordinal))
            return "Sem baixa";
        return Clip(descricao, 80).Length == 0 ? "Sem baixa" : Clip(descricao, 80);
    }

    private static string? MotivoDe(JsonElement eventos)
    {
        string? especifico = null;
        var quandoEspecifico = DateTime.MinValue;
        string? generico = null;
        var quandoGenerico = DateTime.MinValue;
        foreach (var evento in eventos.EnumerateArray())
        {
            var descricao = Texto(evento, "descricao");
            var normal = Normalizar(descricao);
            if (normal.Contains("destru", StringComparison.Ordinal))
                continue;

            var texto = normal + " " + Normalizar(Texto(evento, "detalhe"));
            var conhecido = MotivoConhecido(texto);
            var data = Data(evento);
            if (conhecido is not null)
            {
                if (especifico is null || data >= quandoEspecifico)
                {
                    especifico = conhecido;
                    quandoEspecifico = data;
                }

                continue;
            }

            if (!normal.Contains("nao entregue", StringComparison.Ordinal)
                && !normal.Contains("devolvid", StringComparison.Ordinal)
                && !normal.Contains("recusad", StringComparison.Ordinal))
                continue;
            if (generico is not null && data < quandoGenerico)
                continue;
            quandoGenerico = data;
            generico = Clip(descricao, 160);
        }

        return especifico ?? generico;
    }

    private static string? MotivoConhecido(string normal)
    {
        if (normal.Contains("inexistente", StringComparison.Ordinal) || normal.Contains("nao existe", StringComparison.Ordinal))
            return "Não existe o número";
        if (normal.Contains("insuficiente", StringComparison.Ordinal))
            return "Endereço insuficiente";
        if (normal.Contains("mudou", StringComparison.Ordinal))
            return "Mudou-se";
        if (normal.Contains("ausente", StringComparison.Ordinal))
            return "Ausente";
        if (normal.Contains("recusad", StringComparison.Ordinal))
            return "Recusado";
        if (normal.Contains("nao procurado", StringComparison.Ordinal))
            return "Não procurado";
        if (normal.Contains("falecid", StringComparison.Ordinal))
            return "Falecido";
        if (normal.Contains("desconhecid", StringComparison.Ordinal))
            return "Desconhecido";
        return null;
    }

    private static bool NaoPertence(string texto)
    {
        var normal = Normalizar(texto);
        return normal.Contains("nao pertence", StringComparison.Ordinal) || normal.Contains("sro-009", StringComparison.Ordinal);
    }

    private static string Normalizar(string texto)
    {
        var form = texto.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(form.Length);
        foreach (var ch in form)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                sb.Append(char.ToLowerInvariant(ch));
        }

        return sb.ToString();
    }

    private static string Texto(JsonElement elemento, string nome)
    {
        if (elemento.ValueKind != JsonValueKind.Object || !elemento.TryGetProperty(nome, out var valor))
            return "";
        return valor.ValueKind == JsonValueKind.String ? (valor.GetString() ?? "").Trim() : "";
    }

    private static string Clip(string? texto, int limite)
    {
        var valor = (texto ?? "").Trim();
        return valor.Length <= limite ? valor : valor[..limite];
    }
}
