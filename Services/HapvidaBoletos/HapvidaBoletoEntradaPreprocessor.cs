using System.Text;
using System.Text.RegularExpressions;

namespace SendDoc.Api.Services.HapvidaBoletos;

public interface IHapvidaBoletoEntradaPreprocessor
{
    Task<string> PreprocessAsync(
        string sourceTxtPath,
        string outputTxtPath,
        string nomeArquivoSaida,
        string? empresaOverride,
        bool forcePreprocess,
        CancellationToken ct);
}

/// <summary>
/// Port C# de ClsHapvida.HAPVIDA_SEPACAO_BOLETO (transformacao in-memory, sem split ARQTXT).
/// </summary>
/// <summary>Port C# de ClsHapvida.HAPVIDA_SEPACAO_BOLETO. Paridade: SendDoc-Knowledge/HAPVIDA_BOLETOS_PARITY.md</summary>
public sealed class HapvidaBoletoEntradaPreprocessor : IHapvidaBoletoEntradaPreprocessor
{
    private static readonly HashSet<string> CidadesTrocaEmpEntrega = new(StringComparer.OrdinalIgnoreCase)
    {
        "MARILIA", "JABOTICABAL", "BARRETOS", "SAO JOSE DO RIO PRET"
    };

    private readonly IHapvidaResourceMessageProvider _resources;

    public HapvidaBoletoEntradaPreprocessor(IHapvidaResourceMessageProvider resources)
    {
        _resources = resources;
    }

    public async Task<string> PreprocessAsync(
        string sourceTxtPath,
        string outputTxtPath,
        string nomeArquivoSaida,
        string? empresaOverride,
        bool forcePreprocess,
        CancellationToken ct)
    {
        var nomArqSaida = (nomeArquivoSaida ?? Path.GetFileName(sourceTxtPath)).Trim().ToUpperInvariant();
        var encEntrada = HapvidaEncodingHelper.DetectHapvidaInputEncoding(sourceTxtPath);
        var encSaida = HapvidaEncodingHelper.HapvidaFileEncoding;

        var lines = await File.ReadAllLinesAsync(sourceTxtPath, encEntrada, ct);

        if (!forcePreprocess && IsAlreadyPreprocessed(lines, nomArqSaida))
            return sourceTxtPath;

        // Arquivo ja passou pela SEPACAO: copiar sem re-anexar nome do lote (evita acumulo).
        if (forcePreprocess && IsAlreadyPreprocessed(lines, nomArqSaida))
        {
            await File.WriteAllLinesAsync(outputTxtPath, lines, encSaida, ct);
            return outputTxtPath;
        }

        var outputBlocks = new List<string>();
        var state = new SepacaoState(nomArqSaida, empresaOverride, _resources);

        foreach (var rawLine in lines)
        {
            ct.ThrowIfCancellationRequested();
            state.ContarLinha++;

            if (rawLine.Length == 0) continue;

            if (rawLine[0] == '2')
            {
                if (state.PriImp)
                {
                    state.FlushLin4Merge();
                    var block = state.CurrentBlockText;
                    if (!string.IsNullOrEmpty(block))
                        outputBlocks.Add(block);
                    state.ResetBlock();
                }

                state.StartLine2(rawLine);
            }
            else if (!state.PriImp)
            {
                continue;
            }
            else if (state.PriImp)
            {
                state.ProcessDetailLine(rawLine);
            }
        }

        if (state.PriImp)
        {
            state.FlushLin4Merge();
            var block = state.CurrentBlockText;
            if (!string.IsNullOrEmpty(block))
                outputBlocks.Add(block);
        }

        await using var writer = new StreamWriter(outputTxtPath, append: false, encSaida);
        for (var i = 0; i < outputBlocks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            await writer.WriteAsync(outputBlocks[i]);
            if (i < outputBlocks.Count - 1 && !outputBlocks[i].EndsWith("\r\n", StringComparison.Ordinal))
                await writer.WriteAsync("\r\n");
        }

        await writer.FlushAsync();
        return outputTxtPath;
    }

    public static bool IsAlreadyPreprocessed(IReadOnlyList<string> lines, string nomArqSaida)
    {
        foreach (var line in lines)
        {
            if (line.Length > 0 && line[0] == 'A' &&
                line.EndsWith(nomArqSaida, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private sealed class SepacaoState
    {
        private readonly string _nomArqSaida;
        private readonly string _empresaLetra;
        private readonly IHapvidaResourceMessageProvider _resources;
        private readonly StringBuilder _monta = new();
        private readonly StringBuilder _monta2 = new();
        private readonly List<Lin4Entry> _lin4 = new();
        private readonly List<LinJEntry> _linJ = new();

        public SepacaoState(string nomArqSaida, string? empresaOverride, IHapvidaResourceMessageProvider resources)
        {
            _nomArqSaida = nomArqSaida;
            _resources = resources;

            if (!string.IsNullOrWhiteSpace(empresaOverride))
                _empresaLetra = empresaOverride.Trim().ToUpperInvariant()[..1];
            else if (nomArqSaida.Length > 0 && "HCIPN".Contains(nomArqSaida[0]))
                _empresaLetra = nomArqSaida[..1];
            else
                _empresaLetra = "H";
        }

        public int ContarLinha { get; set; }
        public bool PriImp { get; private set; }
        public string Cidade { get; private set; } = "";
        public bool Existe4 { get; private set; }

        public string CurrentBlockText => _monta.ToString() + _monta2;

        public void ResetBlock()
        {
            _monta.Clear();
            _monta2.Clear();
            _lin4.Clear();
            _linJ.Clear();
            Existe4 = false;
            PriImp = false;
            Cidade = "";
        }

        public void StartLine2(string txt)
        {
            _lin4.Clear();
            _linJ.Clear();
            Existe4 = false;

            var cep = VbMid(txt, 185, 9);
            if (!HapvidaBoletoFormatHelpers.ValidaCep(cep))
            {
                var acerto = HapvidaBoletoFormatHelpers.AcertaCep(cep);
                if (HapvidaBoletoFormatHelpers.ValidaCep(acerto))
                    _monta.Append(VbMid(txt, 1, 184)).Append(acerto).Append(VbMid(txt, 194)).Append("\r\n");
                else
                    _monta.Append(txt).Append("\r\n");
            }
            else
            {
                _monta.Append(txt).Append("\r\n");
            }

            Cidade = VbMid(txt, 194, 20).Trim();
            PriImp = true;
            _monta2.Clear();
        }

        public void ProcessDetailLine(string txt)
        {
            if (txt.Length == 0) return;

            switch (txt[0])
            {
                case '1':
                    ProcessLine1(ref txt);
                    break;
                case 'A':
                    ProcessLineA(txt);
                    break;
                case '3':
                    ProcessLine3(txt);
                    break;
                case 'B':
                    ProcessLineB(txt);
                    break;
                case '4':
                    ProcessLine4(ref txt);
                    break;
                case 'J':
                    ProcessLineJ(txt);
                    break;
                default:
                    _monta2.Append(txt).Append("\r\n");
                    break;
            }
        }

        private void ProcessLine1(ref string txt)
        {
            if (txt.Length == 77)
            {
                var tipo = VbMid(txt, 77, 1).Trim().ToUpperInvariant();
                var email = Regex.Replace(VbMid(txt, 3, 59).Trim(), @"\s", "");
                var obrigacao = VbMid(txt, 62, 15);

                if ((tipo is "S" or "N") &&
                    !string.IsNullOrEmpty(email) &&
                    HapvidaBoletoFormatHelpers.IsValidEmail(email) &&
                    Regex.IsMatch(obrigacao, @"^\d{15}$"))
                {
                    txt = VbMid(txt, 1, 61) + " " + VbMid(txt, 62, txt.Length - 61);
                }
            }

            _monta.Append(AppendEmpresaLetraIfNeeded(txt)).Append("\r\n");
        }

        private string AppendEmpresaLetraIfNeeded(string txt)
        {
            if (txt.TrimEnd().EndsWith(_empresaLetra, StringComparison.OrdinalIgnoreCase))
                return txt.TrimEnd();
            return (txt + _empresaLetra).Trim();
        }

        private string AppendNomArqIfNeeded(string txt)
        {
            if (txt.EndsWith(_nomArqSaida, StringComparison.OrdinalIgnoreCase))
                return txt;
            return txt + _nomArqSaida;
        }

        private void ProcessLineA(string txt)
        {
            var trocaEmpEntrega = CidadesTrocaEmpEntrega.Contains(Cidade);

            if (trocaEmpEntrega && VbMid(txt, 137, 2) == "23")
                _monta.Append(VbMid(txt, 1, 136)).Append("01").Append(VbMid(txt, 139, 118)).Append(_nomArqSaida).Append("\r\n");
            else
                _monta.Append(AppendNomArqIfNeeded(txt)).Append("\r\n");
        }

        private void ProcessLine3(string txt)
        {
            var body = VbMid(txt, 2, 249).Trim();
            var replacement = _resources.LookupReplacement(body);
            if (replacement is not null)
                _monta.Append(VbMid(txt, 1, 1)).Append(HapvidaBoletoFormatHelpers.AlinE(replacement, 249)).Append(VbMid(txt, 251, 6)).Append("\r\n");
            else
                _monta.Append(txt).Append("\r\n");
        }

        private void ProcessLineB(string txt)
        {
            const string prefixoBo = "BO Hapvida tem uma notícia importante para você: neste mês,";
            if (VbMid(txt, 1, 59) == prefixoBo)
                _monta.Append("B1").Append(VbMid(txt, 2, 248)).Append(VbMid(txt, 250, 6)).Append("\r\n");
            else
                _monta.Append("B ").Append(VbMid(txt, 2, 248)).Append(VbMid(txt, 250, 6)).Append("\r\n");
        }

        private void ProcessLine4(ref string txt)
        {
            if (VbMid(txt, 155, 2) == "03" &&
                VbMid(txt, 235, 8) == "00001000" &&
                VbMid(txt, 125, 10) == "0000000000")
            {
                txt = "";
            }

            if (txt.Length > 0)
            {
                _lin4.Add(new Lin4Entry(txt, VbMid(txt, 2, 14)));
                Existe4 = true;
            }
        }

        private void ProcessLineJ(string txt)
        {
            _linJ.Add(new LinJEntry(VbMid(txt, 46, 70), VbMid(txt, 2, 14)));
        }

        public void FlushLin4Merge()
        {
            if (_lin4.Count == 0 && _linJ.Count == 0)
                return;

            Existe4 = false;

            foreach (var lin4Entry in _lin4)
            {
                var lin4 = lin4Entry.Text;
                var codLin4 = lin4Entry.Code;
                var contLin4 = 0;
                var existeJ = false;

                foreach (var dr2 in _linJ.Where(j => j.Code == codLin4).Select(j => j.Text))
                {
                    contLin4++;
                    var msgDr2 = Regex.IsMatch(dr2, "CREDITO");

                    if (contLin4 == 1)
                    {
                        AppendLin4First(lin4, dr2, msgDr2);
                    }
                    else
                    {
                        AppendLin4Continuation(lin4, dr2, msgDr2);
                    }

                    existeJ = true;
                }

                if (!existeJ)
                    _monta.Append(lin4).Append("\r\n");
            }

            _lin4.Clear();
            _linJ.Clear();
        }

        private void AppendLin4First(string lin4, string dr2, bool msgDr2)
        {
            if (string.IsNullOrWhiteSpace(VbMid(lin4, 245, 2)))
            {
                _monta.Append(VbMid(lin4, 1, 164)).Append(HapvidaBoletoFormatHelpers.AlinE(dr2, 111)).Append(VbMid(lin4, 235, 22)).Append("\r\n");
                return;
            }

            var mes = VbMid(lin4, 245, 2);
            var ano = int.TryParse(VbMid(lin4, 247, 4), out var y) ? y : 9999;

            if (mes == "05" && ano < 2025)
            {
                if (msgDr2)
                    dr2 = VbMid(dr2, 1, 164) + HapvidaBoletoFormatHelpers.AlinE(Trim(dr2) + ", RETROATIVO DO MES DE MAIO/25", 111) + VbMid(lin4, 235, 22);
                _monta.Append(VbMid(lin4, 1, 164)).Append(HapvidaBoletoFormatHelpers.AlinE(Trim(dr2) + ", RETROATIVO DO MES DE MAIO/25", 111)).Append(VbMid(lin4, 235, 22)).Append("\r\n");
            }
            else if (mes == "06" && ano < 2025)
            {
                if (msgDr2)
                    dr2 = VbMid(dr2, 1, 164) + HapvidaBoletoFormatHelpers.AlinE(Trim(dr2) + ", RETROATIVO DO MES DE JUNHO/25", 111) + VbMid(dr2, 235, 22);
                _monta.Append(VbMid(lin4, 1, 164)).Append(HapvidaBoletoFormatHelpers.AlinE(Trim(dr2) + ", RETROATIVO DO MES DE JUNHO/25", 111)).Append(VbMid(lin4, 235, 22)).Append("\r\n");
            }
            else if (mes == "07" && ano < 2025)
            {
                if (msgDr2)
                    dr2 = VbMid(dr2, 1, 164) + HapvidaBoletoFormatHelpers.AlinE(Trim(dr2) + ", RETROATIVO DO MES DE JULHO/25", 111) + VbMid(dr2, 235, 22);
                _monta.Append(VbMid(lin4, 1, 164)).Append(HapvidaBoletoFormatHelpers.AlinE(Trim(dr2) + ", RETROATIVO DO MES DE JULHO/25", 111)).Append(VbMid(lin4, 235, 22)).Append("\r\n");
            }
            else
            {
                _monta.Append(VbMid(lin4, 1, 164)).Append(HapvidaBoletoFormatHelpers.AlinE(dr2, 111)).Append(VbMid(lin4, 235, 22)).Append("\r\n");
            }
        }

        private void AppendLin4Continuation(string lin4, string dr2, bool msgDr2)
        {
            var mes = VbMid(lin4, 245, 2);
            var ano = int.TryParse(VbMid(lin4, 247, 4), out var y) ? y : 9999;

            if (mes == "05" && ano < 2025 && !string.IsNullOrWhiteSpace(VbMid(lin4, 245, 2)))
            {
                if (Regex.IsMatch(dr2, "CREDITO"))
                {
                    _monta.Append(HapvidaBoletoFormatHelpers.AlinE("4", 164)).Append(HapvidaBoletoFormatHelpers.AlinE(dr2, 92)).Append("\r\n");
                }
                else if (Regex.IsMatch(dr2, "REF"))
                {
                    if (msgDr2)
                    {
                        var inicio = dr2.IndexOf("REF", StringComparison.Ordinal);
                        if (inicio >= 0)
                            dr2 = dr2[..inicio] + ", REFERENTE REAJUSTE ANUAL DE 2025";
                    }

                    _monta.Append(HapvidaBoletoFormatHelpers.AlinE("4", 164)).Append(HapvidaBoletoFormatHelpers.AlinE(dr2, 92)).Append("\r\n");
                }
            }
            else
            {
                _monta.Append(HapvidaBoletoFormatHelpers.AlinE("4", 164)).Append(HapvidaBoletoFormatHelpers.AlinE(Trim(dr2), 111)).Append(VbMid(lin4, 235, 22)).Append("\r\n");
            }
        }

        private static string Trim(string value) => (value ?? "").Trim();

        private sealed record Lin4Entry(string Text, string Code);

        private sealed record LinJEntry(string Text, string Code);
    }

    private static string VbMid(string value, int start1Based, int length)
        => HapvidaBoletoFormatHelpers.SafeSub(value, start1Based - 1, length);

    private static string VbMid(string value, int start1Based)
        => HapvidaBoletoFormatHelpers.SafeSub(value, start1Based - 1, Math.Max(0, value.Length - (start1Based - 1)));
}
