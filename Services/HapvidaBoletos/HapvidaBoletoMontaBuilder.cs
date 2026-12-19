using System.Text;
using System.Text.RegularExpressions;

namespace SendDoc.Api.Services.HapvidaBoletos;

public interface IHapvidaBoletoMontaBuilder
{
    Task BuildMontaFileAsync(string sourceTxtPath, string outputMontaPath, CancellationToken ct);

    /// <param name="nomeArquivoMonta">Nome original do lote (ex.: C.FI.BI.CO.5832760.TXT), nao o _entrada.txt.</param>
    Task BuildMontaFileAsync(
        string sourceTxtPath,
        string outputMontaPath,
        string nomeArquivoMonta,
        CancellationToken ct);
}

/// <summary>
/// Port C# de ClsHapvida_Email.HAPVIDA_BOLETO_ESPECIAL_NOVO (TXT bulk → monta PostScript).
/// Manter paridade com HAPVIDA_BOLETO_ESPECIAL (VB) — ver SendDoc-Knowledge/HAPVIDA_BOLETOS_PARITY.md
/// </summary>
public sealed class HapvidaBoletoMontaBuilder : IHapvidaBoletoMontaBuilder
{
    private const bool PortalIncludeWithoutEmail = true;

    public Task BuildMontaFileAsync(string sourceTxtPath, string outputMontaPath, CancellationToken ct)
        => BuildMontaFileAsync(sourceTxtPath, outputMontaPath, Path.GetFileName(sourceTxtPath), ct);

    public async Task BuildMontaFileAsync(
        string sourceTxtPath,
        string outputMontaPath,
        string nomeArquivoMonta,
        CancellationToken ct)
    {
        var nomearq = string.IsNullOrWhiteSpace(nomeArquivoMonta)
            ? Path.GetFileName(sourceTxtPath)
            : Path.GetFileName(nomeArquivoMonta).ToUpperInvariant();
        var encoding = Encoding.GetEncoding(1252);

        await using var output = new FileStream(outputMontaPath, FileMode.Create, FileAccess.Write, FileShare.None);
        await using var writer = new StreamWriter(output, encoding);

        var state = new ParserState(nomearq);
        var banco = new HapvidaBoletoBankHelper();

        using var reader = new StreamReader(sourceTxtPath, encoding);
        string? linha;
        while ((linha = await reader.ReadLineAsync(ct)) != null)
        {
            ct.ThrowIfCancellationRequested();
            state.ContarLinha++;
            if (linha.Length == 0) continue;

            var teste = linha[0].ToString();
            if (!"213AB456".Contains(teste)) continue;

            state.Cont1++;
            state.SeqAlfa1 = state.Cont1.ToString().PadLeft(6, '0');

            if (teste == "2")
            {
                if (!state.Primeiro)
                    await FlushBoletoAsync(state, writer, isLast: false, ct);

                state.BeginBoleto(linha, banco);
            }
            else if (state.Primeiro)
            {
                continue;
            }

            ProcessDetailLine(state, banco, linha, teste);
        }

        if (!state.Primeiro)
            await FlushBoletoAsync(state, writer, isLast: true, ct);

        await writer.FlushAsync(ct);
    }

    private static void ProcessDetailLine(ParserState s, HapvidaBoletoBankHelper banco, string linha, string teste)
    {
        if (teste == "1")
        {
            s.EnvioEmail = Regex.Replace(HapvidaBoletoFormatHelpers.SafeSub(linha, 2, 60).Trim(), @"\s", "");
            s.EnvioCodUsuario = HapvidaBoletoFormatHelpers.SafeSub(linha, 62, 15).Trim();
            // vencimento (linha 2) + obrigacao (linha 1) — igual VB Envio_NomePDF
            s.EnvioNomePdf = s.EnvioVenc.Replace("/", "", StringComparison.Ordinal) + s.EnvioCodUsuario;
            s.TipoEnvio = HapvidaBoletoFormatHelpers.SafeSub(linha, 77, 1).Trim().ToUpperInvariant();

            if (!string.IsNullOrEmpty(s.EnvioEmail) && HapvidaBoletoFormatHelpers.IsValidEmail(s.EnvioEmail))
                s.SaidaEmail = true;
        }
        else if (teste == "A")
        {
            s.ProcessLineA(linha, banco);
        }
        else if (teste == "3")
        {
            s.ProcessLine3(linha);
        }
        else if (teste == "B")
        {
            s.ProcessLineB(linha);
        }
        else if (teste == "4")
        {
            s.ProcessLine4(linha);
        }
        else if (teste == "5")
        {
            s.ProcessLine5(linha);
        }
        else if (teste == "6")
        {
            s.ProcessLine6(linha);
        }

        if (teste == "A")
        {
            s.Lista.Add(s.Reg1.ToUpperInvariant() + "|" + s.Dctc + "|" + s.CodBarras + "|" + s.LinhaDigitavel + "|" +
                        s.Valor + "|" + s.Mensalidade + "|" + s.Desconto + "|" + s.Odonto + "|" + s.TaxaCob + "|" +
                        s.Fator + "|" + s.Outros + "|" + s.TotFat);
        }

        if (teste != "2" && !string.IsNullOrWhiteSpace(s.Concatena))
        {
            s.Lista.Add(s.Concatena);
            s.Concatena = "";
        }
    }

    private static async Task FlushBoletoAsync(ParserState s, StreamWriter writer, bool isLast, CancellationToken ct)
    {
        if (s.Reaj)
            s.Lista.Add("71" + HapvidaBoletoFormatHelpers.AlinE(s.TMedica + s.TOdonto + s.NumPar, 5));
        else
            s.Lista.Add("71");

        var monta = BuildMontaBlock(s, isLast);
        var shouldWrite = s.SaidaEmail || PortalIncludeWithoutEmail;
        if (shouldWrite && !string.IsNullOrEmpty(monta))
        {
            await writer.WriteAsync(monta);
            await writer.FlushAsync();
        }

        s.Lista.Clear();
        s.ContSeq = 0;
    }

    private static string BuildMontaBlock(ParserState s, bool isLast)
    {
        var sb = new StringBuilder();
        var cont = 0;
        string seqAlfa = "000000";

        foreach (var regent in s.Lista)
        {
            if (regent.Length < 2) continue;

            if (regent.StartsWith("11", StringComparison.Ordinal))
            {
                cont++;
                seqAlfa = cont.ToString().PadLeft(6, '0');
            }

            if (regent.StartsWith("11", StringComparison.Ordinal))
            {
                var nomePdf = string.IsNullOrWhiteSpace(s.EnvioNomePdf)
                    ? s.NomeArq.ToUpperInvariant()
                    : s.EnvioNomePdf + ".TXT";

                sb.Append(regent).Append('|').Append(seqAlfa).Append('|').Append(nomePdf)
                    .Append('|').Append(s.DtCompetencia).Append("\r\n");
            }
            else
            {
                sb.Append(regent).Append("\r\n");
            }
        }

        return sb.ToString();
    }

    private sealed class ParserState
    {
        public ParserState(string nomeArq) => NomeArq = nomeArq;

        public string NomeArq { get; }
        public int ContarLinha { get; set; }
        public int Cont1 { get; set; }
        public int ContSeq { get; set; }
        public string SeqAlfa1 { get; set; } = "000001";
        public bool Primeiro { get; set; } = true;
        public bool SaidaEmail { get; set; }
        public bool Reaj { get; set; }
        public bool ReajNome { get; set; }
        public bool Pri3 { get; set; } = true;
        public bool PriB { get; set; } = true;
        public bool Pri4 { get; set; } = true;
        public bool Pri5 { get; set; } = true;
        public bool Pri6 { get; set; } = true;

        public List<string> Lista { get; } = new();
        public string Concatena { get; set; } = "";
        public string Reg1 { get; set; } = "";
        public string DtCompetencia { get; set; } = "";

        public string TipoEnvio { get; set; } = "";
        public string Empresa { get; set; } = "";
        public string BancoId { get; set; } = "";
        public string IdBanco { get; set; } = "033";
        public string Carteira { get; set; } = "101";
        public string Vltitulo { get; set; } = "";
        public string Valor { get; set; } = "";
        public string VencStr { get; set; } = "";
        public DateTime VencDate { get; set; }
        public string Dctc { get; set; } = HapvidaBoletoFormatHelpers.PadDctc(" ");
        public string CodBarras { get; set; } = "";
        public string LinhaDigitavel { get; set; } = "";
        public string Mensalidade { get; set; } = "";
        public string Desconto { get; set; } = "";
        public string Odonto { get; set; } = "";
        public string TaxaCob { get; set; } = "";
        public string Fator { get; set; } = "";
        public string Outros { get; set; } = "";
        public string TotFat { get; set; } = "";
        public string EmpEnt { get; set; } = "99";
        public string Retroativo { get; set; } = "";
        public string NumPar { get; set; } = "";
        public string TMedica { get; set; } = "";
        public string TOdonto { get; set; } = "";

        public string EnvioEmail { get; set; } = "";
        public string EnvioCodUsuario { get; set; } = "";
        public string EnvioNome { get; set; } = "";
        public string EnvioCpf { get; set; } = "";
        public string EnvioVenc { get; set; } = "";
        public string EnvioMesRef { get; set; } = "";
        public string EnvioValor { get; set; } = "";
        public string EnvioNomePdf { get; set; } = "";
        public string EnvioDebitoAut { get; set; } = "";
        public string EnvioContrato { get; set; } = "";

        public void BeginBoleto(string linha, HapvidaBoletoBankHelper banco)
        {
            Lista.Clear();
            Reg1 = "11 " + HapvidaBoletoFormatHelpers.SafeSub(linha, 0, 256);
            DtCompetencia = HapvidaBoletoFormatHelpers.FormatData(HapvidaBoletoFormatHelpers.SafeSub(linha, 256, 8)) +
                            " a " +
                            HapvidaBoletoFormatHelpers.FormatData(HapvidaBoletoFormatHelpers.SafeSub(linha, 264, 8));
            Pri3 = PriB = Pri4 = Pri5 = Pri6 = true;
            Reaj = false;
            Retroativo = "";
            NumPar = "";
            SaidaEmail = false;
            BancoId = HapvidaBoletoFormatHelpers.SafeSub(linha, 229, 1);
            CodBarras = "";
            LinhaDigitavel = "";

            VencStr = HapvidaBoletoFormatHelpers.SafeSub(linha, 1, 2) + "/" +
                      HapvidaBoletoFormatHelpers.SafeSub(linha, 3, 2) + "/" +
                      HapvidaBoletoFormatHelpers.SafeSub(linha, 5, 4);
            VencDate = HapvidaBoletoFormatHelpers.ParseVencimentoFromLine2(linha);

            HapvidaBoletoBarcodeHelper.ApplyBancoFromLine2(
                BancoId,
                v => IdBanco = v,
                v => Carteira = v,
                banco);

            Vltitulo = HapvidaBoletoFormatHelpers.SafeSub(linha, 58, 10);
            Valor = HapvidaBoletoFormatHelpers.ValorMoeda(Vltitulo);
            while (Valor.Length < 15) Valor = " " + Valor;

            EnvioCodUsuario = HapvidaBoletoFormatHelpers.SafeSub(linha, 17, 11);
            EnvioNome = HapvidaBoletoFormatHelpers.SafeSub(linha, 68, 36).Trim();
            EnvioCpf = HapvidaBoletoFormatHelpers.SafeSub(linha, 215, 11);
            EnvioVenc = HapvidaBoletoFormatHelpers.FormatData(HapvidaBoletoFormatHelpers.SafeSub(linha, 1, 8));
            EnvioMesRef = HapvidaBoletoFormatHelpers.BuscaMes(HapvidaBoletoFormatHelpers.SafeSub(linha, 3, 2)) + "/" +
                          HapvidaBoletoFormatHelpers.SafeSub(linha, 5, 4);
            EnvioValor = HapvidaBoletoFormatHelpers.ValorMoeda(Vltitulo);
            EnvioNomePdf = EnvioCodUsuario + HapvidaBoletoFormatHelpers.SafeSub(linha, 1, 8);
            EnvioDebitoAut = HapvidaBoletoFormatHelpers.SafeSub(linha, 250, 1);
            EnvioContrato = HapvidaBoletoFormatHelpers.SafeSub(linha, 17, 11);

            Primeiro = false;
        }

        public void ProcessLineA(string linha, HapvidaBoletoBankHelper banco)
        {
            Empresa = HapvidaBoletoFormatHelpers.SafeSub(linha, 256, 1);
            Concatena = "21 " + linha;
            EmpEnt = HapvidaBoletoFormatHelpers.SafeSub(linha, 136, 2);

            Mensalidade = Pad15(HapvidaBoletoFormatHelpers.ValorMoeda(HapvidaBoletoFormatHelpers.SafeSub(linha, 1, 14)));
            Desconto = Pad15(HapvidaBoletoFormatHelpers.ValorMoeda(HapvidaBoletoFormatHelpers.SafeSub(linha, 85, 14)));
            Odonto = Pad15(HapvidaBoletoFormatHelpers.ValorMoeda(HapvidaBoletoFormatHelpers.SafeSub(linha, 15, 14)));
            TaxaCob = Pad15(HapvidaBoletoFormatHelpers.ValorMoeda(HapvidaBoletoFormatHelpers.SafeSub(linha, 29, 14)));
            Fator = Pad15(HapvidaBoletoFormatHelpers.ValorMoeda(HapvidaBoletoFormatHelpers.SafeSub(linha, 43, 14)));

            if (Regex.IsMatch(HapvidaBoletoFormatHelpers.SafeSub(linha, 66, 3), "-"))
                Outros = Pad6("-" + HapvidaBoletoFormatHelpers.ValorMoeda(HapvidaBoletoFormatHelpers.SafeSub(linha, 66, 5)));
            else
                Outros = Pad6(HapvidaBoletoFormatHelpers.ValorMoeda(HapvidaBoletoFormatHelpers.SafeSub(linha, 66, 5)));
            TotFat = Pad15(HapvidaBoletoFormatHelpers.ValorMoeda(HapvidaBoletoFormatHelpers.SafeSub(linha, 71, 14)));

            var campolivre = HapvidaBoletoBarcodeHelper.MontaCampoLivre(linha, BancoId, Empresa, Carteira);
            if (campolivre != null)
            {
                CodBarras = banco.MontaCodBarras(IdBanco, "9", Vltitulo, VencDate, campolivre);
                LinhaDigitavel = banco.MontaLinha(CodBarras);
            }
        }

        public void ProcessLine3(string linha)
        {
            if (Pri3) { Concatena = "31 " + linha; Pri3 = false; }
            else Concatena = " 1 " + linha;
        }

        public void ProcessLineB(string linha)
        {
            if (PriB) { Concatena = "41 " + linha.ToUpperInvariant(); PriB = false; }
            else Concatena = " 1 " + linha.ToUpperInvariant();
        }

        public void ProcessLine4(string linha)
        {
            if (Pri4)
            {
                ApplyLine4First(linha);
                Pri4 = false;
            }
            else if (!string.IsNullOrWhiteSpace(HapvidaBoletoFormatHelpers.SafeSub(linha, 114, 49).Trim()))
            {
                ApplyLine4Continuation(linha);
            }
            else
            {
                Concatena = "   " + linha;
            }
        }

        public void ProcessLine5(string linha)
        {
            // Layout antigo: valor pos. 2-13, venc 14-23. Novo (a partir de 03/12/2026): valor 2-15, venc 16-25.
            // Detecta por linha (dd/MM/yyyy) para nao quebrar arquivos antigos. Saida FAC inalterada.
            var layoutNovo = Linha5EhData(HapvidaBoletoFormatHelpers.SafeSub(linha, 15, 10))
                && !Linha5EhData(HapvidaBoletoFormatHelpers.SafeSub(linha, 13, 10));
            var rawVal = HapvidaBoletoFormatHelpers.SafeSub(linha, 1, layoutNovo ? 14 : 12)
                .Replace(",", "", StringComparison.Ordinal)
                .Replace(".", "", StringComparison.Ordinal)
                .Trim();
            var val = HapvidaBoletoFormatHelpers.ValorMoeda(rawVal);
            var venc = HapvidaBoletoFormatHelpers.SafeSub(linha, layoutNovo ? 15 : 13, 10);
            var prefix = Pri5 ? "61 " : " 1 ";
            Concatena = prefix + "5" + HapvidaBoletoFormatHelpers.AlinE(venc, 12) +
                        HapvidaBoletoFormatHelpers.AlinD(val, 15);
            Pri5 = false;
        }

        private static bool Linha5EhData(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length != 10) return false;
            return char.IsDigit(s[0]) && char.IsDigit(s[1]) && s[2] == '/' &&
                   char.IsDigit(s[3]) && char.IsDigit(s[4]) && s[5] == '/' &&
                   char.IsDigit(s[6]) && char.IsDigit(s[7]) && char.IsDigit(s[8]) && char.IsDigit(s[9]);
        }

        public void ProcessLine6(string linha)
        {
            Concatena = (Pri6 ? "81 " : " 1 ") + BuildLine6Body(linha);
            Pri6 = false;
        }

        private static string BuildLine6Body(string linha)
        {
            var part1 = "6" +
                        HapvidaBoletoFormatHelpers.AlinE(HapvidaBoletoFormatHelpers.FormatData(HapvidaBoletoFormatHelpers.SafeSub(linha, 5, 8)), 12) +
                        HapvidaBoletoFormatHelpers.AlinE(HapvidaBoletoFormatHelpers.SafeSub(linha, 13, 11), 15) +
                        HapvidaBoletoFormatHelpers.AlinE(HapvidaBoletoFormatHelpers.SafeSub(linha, 27, 48), 48) +
                        HapvidaBoletoFormatHelpers.AlinE(HapvidaBoletoFormatHelpers.SafeSub(linha, 84, 70), 70) +
                        HapvidaBoletoFormatHelpers.AlinE(HapvidaBoletoFormatHelpers.SafeSub(linha, 216, 12).Replace(".", ","), 12) +
                        HapvidaBoletoFormatHelpers.AlinE(HapvidaBoletoFormatHelpers.SafeSub(linha, 204, 12).Replace(".", ","), 12) +
                        HapvidaBoletoFormatHelpers.AlinE(HapvidaBoletoFormatHelpers.SafeSub(linha, 228, 3).Replace(".", ","), 12) + "\r\n";
            part1 += HapvidaBoletoFormatHelpers.AlinE(" ", 79) +
                      HapvidaBoletoFormatHelpers.AlinE(HapvidaBoletoFormatHelpers.SafeSub(linha, 157, 53).Trim(), 53);
            return part1;
        }

        private void ApplyLine4First(string linha)
        {
            TMedica = "";
            TOdonto = "";
            ApplyLine4Core(linha, "51 ");
        }

        private void ApplyLine4Continuation(string linha)
        {
            var mesniver = HapvidaBoletoFormatHelpers.SafeSub(linha, 285, 2);
            var resultmes = PadMes(HapvidaBoletoFormatHelpers.BuscaMes(mesniver));
            var tpass = HapvidaBoletoFormatHelpers.SafeSub(linha, 154, 2);
            ApplyNumparRetroativoMedica(mesniver, tpass);

            var valormens = FormatValormens(linha);
            var reajanual = FormatReajAnual(linha);
            ApplyReaj(reajanual);

            var txttpass = TipoPlano(tpass);
            if (tpass == "02") TMedica = "M";
            ApplyReajNomeContinuation(linha, tpass, ref txttpass, reajanual);

            Concatena = BuildLine4Concat(linha, "   ", mesniver, resultmes, valormens, reajanual, txttpass);
        }

        private void ApplyLine4Core(string linha, string prefix)
        {
            var mesniver = HapvidaBoletoFormatHelpers.SafeSub(linha, 285, 2);
            var resultmes = PadMes(HapvidaBoletoFormatHelpers.BuscaMes(mesniver));
            var tpass = HapvidaBoletoFormatHelpers.SafeSub(linha, 154, 2);
            ApplyNumparRetroativoMedica(mesniver, tpass);

            var valormens = FormatValormens(linha);
            var reajanual = FormatReajAnual(linha);
            ApplyReaj(reajanual);

            var txttpass = TipoPlano(tpass);
            ApplyReajNome(linha, tpass, ref txttpass, reajanual);

            Concatena = BuildLine4Concat(linha, prefix, mesniver, resultmes, valormens, reajanual, txttpass);
        }

        private string BuildLine4Concat(string linha, string prefix, string mesniver, string resultmes,
            string valormens, string reajanual, string txttpass)
        {
            var anos = Retroativo == "R"
                ? mesniver + "/2021|" + mesniver + "/2022"
                : mesniver + "/2022|" + mesniver + "/2023";
            return prefix + linha.TrimEnd() + "|" + resultmes + "|" + valormens + "|" + reajanual + "|" +
                   HapvidaBoletoFormatHelpers.AlinE(txttpass, 17) + "|" +
                   HapvidaBoletoFormatHelpers.AlinE(TMedica + TOdonto, 5) + "|" + anos;
        }

        private static string PadMes(string resultmes)
        {
            while (resultmes.Length < 10) resultmes += " ";
            return resultmes;
        }

        private void ApplyReaj(string reajanual)
        {
            var trimmed = reajanual.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed == "0,00%")
                ReajNome = false;
            else
            {
                Reaj = true;
                ReajNome = true;
            }
        }

        private void ApplyReajNome(string linha, string tpass, ref string txttpass, string reajanual)
        {
            if (!ReajNome) return;
            var plano = HapvidaBoletoFormatHelpers.SafeSub(linha, 69, 8);
            TMedica = "";
            TOdonto = "";
            if (tpass == "01")
            {
                txttpass = "MÉDICA";
                TMedica = "M" + Retroativo;
            }
            else if (tpass == "02")
            {
                txttpass = "MED+ODON";
                TMedica = "M" + Retroativo;
                if (Linha4TemReajusteOdonto(linha))
                    TOdonto = plano is "UNIPLAM " or "FREE LIF" ? "O" + Retroativo : "O";
            }
            else if (tpass == "03" && !string.IsNullOrWhiteSpace(reajanual.Trim()))
            {
                txttpass = "ODONTOLÓGICA";
                TOdonto = plano is "UNIPLAM " or "FREE LIF" ? "O" + Retroativo : "O";
            }
        }

        private void ApplyReajNomeContinuation(string linha, string tpass, ref string txttpass, string reajanual)
        {
            if (!ReajNome) return;
            var plano = HapvidaBoletoFormatHelpers.SafeSub(linha, 69, 8);
            if (tpass == "01")
            {
                txttpass = "MÉDICA";
                TMedica = "M" + Retroativo;
            }
            else if (tpass == "02")
            {
                txttpass = "MED+ODON";
                TMedica = "M" + Retroativo;
                if (Linha4TemReajusteOdonto(linha))
                    TOdonto = plano is "UNIPLAM " or "FREE LIF" ? "O" + Retroativo : "O";
            }
            else if (tpass == "03" && !string.IsNullOrWhiteSpace(reajanual.Trim()))
            {
                txttpass = "ODONTOLÓGICA";
                TOdonto = plano is "UNIPLAM " or "FREE LIF" ? "O" + Retroativo : "O";
            }
        }

        private static string FormatValormens(string linha)
        {
            var intPart = HapvidaBoletoFormatHelpers.SafeSub(linha, 124, 8);
            var decPart = HapvidaBoletoFormatHelpers.SafeSub(linha, 132, 2);
            var raw = Regex.IsMatch(intPart, "-")
                ? intPart.Replace("-", "") + decPart
                : intPart + decPart;
            var valormens = HapvidaBoletoFormatHelpers.ValorMoeda(raw);
            while (valormens.Length < 11) valormens = " " + valormens;
            return valormens;
        }

        private static string FormatReajAnual(string linha)
        {
            string reaj;
            if (Regex.IsMatch(HapvidaBoletoFormatHelpers.SafeSub(linha, 275, 8), "-"))
            {
                var raw = HapvidaBoletoFormatHelpers.SafeSub(linha, 275, 6).Replace("-", "0") +
                          HapvidaBoletoFormatHelpers.SafeSub(linha, 281, 2);
                reaj = "-" + HapvidaBoletoFormatHelpers.ValorMoeda(raw) + "%";
            }
            else
            {
                var raw = HapvidaBoletoFormatHelpers.SafeSub(linha, 275, 6) +
                          HapvidaBoletoFormatHelpers.SafeSub(linha, 281, 2);
                reaj = HapvidaBoletoFormatHelpers.ValorMoeda(raw) + "%";
            }

            if (reaj == "0,00%")
                reaj = "";

            while (reaj.Length < 9)
                reaj = " " + reaj;

            return reaj;
        }

        private void ApplyNumparRetroativoMedica(string mesniver, string tpass)
        {
            if (tpass is "01" or "02")
            {
                NumPar = "";
                if (mesniver is "05" or "06")
                {
                    Retroativo = "R";
                    NumPar = mesniver == "05" ? "1" : "2";
                }
                else
                {
                    Retroativo = "";
                }
            }
            else if (tpass == "03")
            {
                if (mesniver is "05" or "06")
                    Retroativo = "R";
                else
                    Retroativo = "";
            }
        }

        private static bool Linha4TemReajusteOdonto(string linha)
        {
            var raw = HapvidaBoletoFormatHelpers.SafeSub(linha, 275, 8).Replace("-", "");
            return raw != "00000000";
        }

        private static string TipoPlano(string tpass) => tpass switch
        {
            "01" => "MÉDICA",
            "02" => "MED+ODON",
            "03" => "ODONTOLÓGICA",
            _ => ""
        };

        private static string Pad15(string v) { while (v.Length < 15) v = " " + v; return v; }
        private static string Pad6(string v) { while (v.Length < 6) v = " " + v; return v; }
    }
}
