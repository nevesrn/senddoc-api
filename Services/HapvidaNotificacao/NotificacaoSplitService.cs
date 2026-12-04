using System.Text;
using System.Text.RegularExpressions;

namespace SendDoc.Api.Services.HapvidaNotificacao;

public sealed class NotificacaoSplitResult
{
    public string PipelineBaseDir { get; set; } = "";
    public string CaminhoRecebido { get; set; } = "";
    public string? CaminhoZip { get; set; }
    public string? CaminhoEmail { get; set; }
    public string? CaminhoImpresso { get; set; }
    public string? CaminhoErro { get; set; }
    public int QtdTotal { get; set; }
    public int QtdEmail { get; set; }
    public int QtdImpresso { get; set; }
    public int QtdErro { get; set; }
}

/// <summary>
/// Split pos-download (espelha ProcessoMonitoraApiArquivos / Recupera).
/// </summary>
public static class NotificacaoSplitService
{
    private static readonly string[] PfCodigosEntregaValidos =
    {
        "S", "SS PF", "SS PJB", "SS PAB", "SS PJBD",
        "SN PF", "SN PJB", "SN PAD", "SN PJBD"
    };

    public static NotificacaoSplitResult Processar(
        string caminhoTxt,
        string raiz,
        string tipoArquivo,
        string? caminhoZip = null,
        string? diaPasta = null)
    {
        if (string.IsNullOrWhiteSpace(caminhoTxt) || !File.Exists(caminhoTxt))
            throw new FileNotFoundException("Arquivo NT nao encontrado.", caminhoTxt);

        var nomeOriginal = Path.GetFileName(caminhoTxt);
        var dia = string.IsNullOrWhiteSpace(diaPasta)
            ? DateTime.Now.ToString("yyyyMMdd")
            : diaPasta.Trim();
        var pipelineBase = Path.Combine(raiz, "Downloads", "Notificacao", dia);
        var dirImpresso = Path.Combine(pipelineBase, "Impresso");
        var dirEmail = Path.Combine(pipelineBase, "Email");
        var dirZipados = Path.Combine(pipelineBase, "Zipados");
        var dirErros = Path.Combine(pipelineBase, "Erros");
        var dirIn11 = Path.Combine(pipelineBase, "IN11");

        EnsureDir(dirImpresso);
        EnsureDir(dirEmail);
        EnsureDir(dirZipados);
        EnsureDir(dirErros);
        EnsureDir(dirIn11);

        var baseName = Path.GetFileNameWithoutExtension(nomeOriginal)?.ToUpperInvariant() ?? nomeOriginal;
        var ext = Path.GetExtension(nomeOriginal);
        if (string.IsNullOrEmpty(ext)) ext = ".TXT";

        string caminhoRecebido = caminhoTxt;
        string? caminhoZipDestino = null;
        if (!string.IsNullOrWhiteSpace(caminhoZip) && File.Exists(caminhoZip))
        {
            caminhoZipDestino = Path.Combine(dirZipados, Path.GetFileName(caminhoZip));
            if (!PathsEqual(caminhoZip, caminhoZipDestino))
                File.Copy(caminhoZip, caminhoZipDestino, overwrite: true);
            else
                caminhoZipDestino = caminhoZip;
        }
        else
        {
            caminhoRecebido = Path.Combine(dirZipados, nomeOriginal);
            if (!PathsEqual(caminhoTxt, caminhoRecebido))
                File.Copy(caminhoTxt, caminhoRecebido, overwrite: true);
            else
                caminhoRecebido = caminhoTxt;
        }

        var caminhoEmail = Path.Combine(dirEmail, baseName + "_EMAIL" + ext);
        var caminhoImpresso = Path.Combine(dirImpresso, baseName + "_IMPRESSAO" + ext);
        var caminhoErro = Path.Combine(dirErros, baseName + "_ERRO" + ext);

        var encoding = Encoding.Default;
        var qtdTotal = 0;
        var qtdEmail = 0;
        var qtdImpresso = 0;
        var qtdErro = 0;

        string? footer = null;
        var blocoAtual = new StringBuilder();
        var primeiroRegistro = true;
        var destinoEmail = false;
        var destinoErro = false;

        using (var entrada = new StreamReader(caminhoTxt, encoding))
        using (var saidaEmail = new StreamWriter(caminhoEmail, false, encoding))
        using (var saidaImpresso = new StreamWriter(caminhoImpresso, false, encoding))
        using (var saidaErro = new StreamWriter(caminhoErro, false, encoding))
        {
            string? linha;
            while ((linha = entrada.ReadLine()) != null)
            {
                if (string.IsNullOrEmpty(linha)) continue;
                var tipoLinha = Slice(linha, 1, 2);

                switch (tipoLinha)
                {
                    case "00":
                        saidaEmail.WriteLine(linha);
                        saidaImpresso.WriteLine(linha);
                        saidaErro.WriteLine(linha);
                        break;

                    case "01":
                        if (!primeiroRegistro)
                            FlushBloco(blocoAtual, destinoErro, destinoEmail, saidaErro, saidaEmail, saidaImpresso,
                                ref qtdErro, ref qtdEmail, ref qtdImpresso);

                        blocoAtual.Clear();
                        blocoAtual.AppendLine(linha);
                        qtdTotal++;
                        primeiroRegistro = false;

                        // Recupera HAPVIDA_NOTIFICACAO_EMAIL: so e-mail x impresso (@ col 447); nao ha pasta Erros por cod. entrega.
                        var temEmail = TemEmailValidoRecupera(linha);
                        destinoErro = false;
                        destinoEmail = temEmail;
                        break;

                    case "99":
                        footer = linha;
                        break;

                    default:
                        if (tipoLinha != "00")
                            blocoAtual.AppendLine(linha);
                        break;
                }
            }

            if (!primeiroRegistro)
                FlushBloco(blocoAtual, destinoErro, destinoEmail, saidaErro, saidaEmail, saidaImpresso,
                    ref qtdErro, ref qtdEmail, ref qtdImpresso);

            if (!string.IsNullOrEmpty(footer))
            {
                saidaEmail.WriteLine(footer);
                saidaImpresso.WriteLine(footer);
                if (qtdErro > 0)
                    saidaErro.WriteLine(footer);
            }
        }

        if (qtdErro == 0 && File.Exists(caminhoErro))
            File.Delete(caminhoErro);

        return new NotificacaoSplitResult
        {
            PipelineBaseDir = pipelineBase,
            CaminhoRecebido = caminhoTxt,
            CaminhoZip = caminhoZipDestino ?? caminhoRecebido,
            CaminhoEmail = qtdEmail > 0 ? caminhoEmail : null,
            CaminhoImpresso = qtdImpresso > 0 ? caminhoImpresso : null,
            CaminhoErro = qtdErro > 0 ? caminhoErro : null,
            QtdTotal = qtdTotal,
            QtdEmail = qtdEmail,
            QtdImpresso = qtdImpresso,
            QtdErro = qtdErro
        };
    }

    private static void FlushBloco(
        StringBuilder bloco,
        bool destinoErro,
        bool destinoEmail,
        StreamWriter saidaErro,
        StreamWriter saidaEmail,
        StreamWriter saidaImpresso,
        ref int qtdErro,
        ref int qtdEmail,
        ref int qtdImpresso)
    {
        if (bloco.Length == 0) return;
        var texto = bloco.ToString();
        if (destinoErro)
        {
            saidaErro.Write(texto);
            qtdErro++;
        }
        else if (destinoEmail)
        {
            saidaEmail.Write(texto);
            qtdEmail++;
        }
        else
        {
            saidaImpresso.Write(texto);
            qtdImpresso++;
        }
    }

    internal static bool ValidarCodigoEntrega(string linha, string tipoArquivo)
    {
        if (string.Equals(tipoArquivo, "PJ", StringComparison.OrdinalIgnoreCase)
            || string.Equals(tipoArquivo, "PME", StringComparison.OrdinalIgnoreCase))
        {
            if (linha.Length < 600) return false;
            return Slice(linha, 600, 1).Equals("S", StringComparison.OrdinalIgnoreCase);
        }

        // NT API: linhas PF costumam ter 601 colunas (nao 603).
        if (linha.Length < 601) return false;

        var codigo = Slice(linha, 597, 7).Trim();
        if (string.IsNullOrEmpty(codigo)) return false;

        foreach (var permitido in PfCodigosEntregaValidos)
        {
            if (codigo.Equals(permitido, StringComparison.OrdinalIgnoreCase))
                return true;
            if (codigo.EndsWith(permitido, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>Recupera ClsHapvida.HAPVIDA_NOTIFICACAO_EMAIL — Trim(Mid(TXT, 447, 70)).</summary>
    internal static bool TemEmailValidoRecupera(string linha)
        => Regex.IsMatch(Slice(linha, 447, 70).Trim(), "@");

    internal static bool TemEmailValido(string linha, string tipoArquivo, string nomeArquivo)
        => TemEmailValidoRecupera(linha);

    private static string Slice(string s, int start1Based, int length)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var idx = start1Based - 1;
        if (idx >= s.Length) return "";
        if (idx + length > s.Length)
            length = s.Length - idx;
        return s.Substring(idx, length);
    }

    private static void EnsureDir(string path)
    {
        if (!Directory.Exists(path))
            Directory.CreateDirectory(path);
    }

    private static bool PathsEqual(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return false;
        if (string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase))
            return true;

        var tailA = TailAposNotificacao(a);
        var tailB = TailAposNotificacao(b);
        if (!string.IsNullOrEmpty(tailA) && string.Equals(tailA, tailB, StringComparison.OrdinalIgnoreCase))
            return true;

        try
        {
            return string.Equals(
                Path.GetFullPath(a).TrimEnd('\\'),
                Path.GetFullPath(b).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string TailAposNotificacao(string path)
    {
        var p = path.Replace('/', '\\').Trim();
        var idx = p.LastIndexOf("\\Notificacao\\", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) idx = p.LastIndexOf("\\NOTIFICACAO\\", StringComparison.OrdinalIgnoreCase);
        return idx < 0 ? "" : p.Substring(idx).TrimEnd('\\');
    }
}
