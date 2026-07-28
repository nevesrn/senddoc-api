using System.Text;
using System.Text.RegularExpressions;

namespace SendDoc.Api.Services.ProcessAnalysis;

internal sealed class RecuperaMethodAnalyzer
{
    private readonly Dictionary<string, string> _classFiles;
    private readonly Dictionary<string, string> _fileCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _analyzing = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, string> ResourceLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["resource"] = "Mapa de trocas de mensagem (texto original # texto novo)",
        ["resourceMatricula"] = "Lista de matriculas/contratos",
        ["resourceEnderecos"] = "Mapa UF;Cidade;Bairro;CodEntrega;Sigla",
        ["resouceContratosBio"] = "Contratos Bio",
        ["resourceContratosBio"] = "Contratos Bio",
    };

    public RecuperaMethodAnalyzer(string recuperaSourceDir)
    {
        _classFiles = Directory.Exists(recuperaSourceDir)
            ? Directory.GetFiles(recuperaSourceDir, "Cls*.vb", SearchOption.TopDirectoryOnly)
                .Concat(Directory.GetFiles(recuperaSourceDir, "Cls*.VB", SearchOption.TopDirectoryOnly))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    p => Path.GetFileNameWithoutExtension(p),
                    p => p,
                    StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (_classFiles.TryGetValue("ClsRecuperaGenerated", out var genPath))
            _classFiles["ClsRecuperaGenerated"] = genPath;
    }

    public MethodAnalysis? Analyze(string? className, string? methodName)
    {
        if (string.IsNullOrWhiteSpace(className) || string.IsNullOrWhiteSpace(methodName))
            return null;

        if (!_classFiles.TryGetValue(className, out var filePath))
            return null;

        if (!_fileCache.TryGetValue(filePath, out var content))
        {
            content = ReadAllText(filePath);
            _fileCache[filePath] = content;
        }

        var body = ExtractMethodBody(content, methodName);
        if (body is null)
            return null;

        return AnalyzeBody(content, className, methodName, body, Path.GetFileName(filePath), depth: 0);
    }

    private MethodAnalysis AnalyzeBody(
        string fileContent,
        string className,
        string methodName,
        string body,
        string fileName,
        int depth)
    {
        var details = new List<string>();
        var lines = fileContent.Split('\n');
        var methodLine = FindMethodLineIndex(lines, methodName);
        var xmlDoc = methodLine >= 0 ? ExtractXmlDocLines(lines, methodLine) : [];

        if (xmlDoc.Count > 0)
        {
            details.Add("Documentacao VB (regras de negocio):");
            foreach (var line in xmlDoc.Take(20))
                details.Add("  • " + line);
        }

        if (body.Contains("OpenFileDialog", StringComparison.OrdinalIgnoreCase))
        {
            var multi = body.Contains("Multiselect = True", StringComparison.OrdinalIgnoreCase)
                || body.Contains(".Multiselect = True", StringComparison.OrdinalIgnoreCase);
            details.Add(multi
                ? "Entrada: operador seleciona um ou mais arquivos via janela Abrir arquivo."
                : "Entrada: operador seleciona arquivo via janela Abrir arquivo.");
        }

        if (body.Contains("IsUtf8", StringComparison.OrdinalIgnoreCase)
            || body.Contains("ConvertToAnsi", StringComparison.OrdinalIgnoreCase))
            details.Add("Converte arquivo UTF-8 para ANSI antes de processar.");

        if (body.Contains("StreamReader", StringComparison.OrdinalIgnoreCase)
            || body.Contains("ReadLine", StringComparison.OrdinalIgnoreCase)
            || body.Contains("ReadAllLines", StringComparison.OrdinalIgnoreCase))
            details.Add("Leitura linha a linha do arquivo de entrada.");

        if (body.Contains(".Split(\";\")", StringComparison.OrdinalIgnoreCase)
            || body.Contains("Split(\";\")", StringComparison.OrdinalIgnoreCase)
            || body.Contains(".Split(\"#\")", StringComparison.OrdinalIgnoreCase))
            details.Add("Usa campos separados por delimitador (; ou #) em arquivos auxiliares (resources).");

        if (body.Contains("Mid(", StringComparison.OrdinalIgnoreCase))
            details.Add("Formato posicional: extrai campos por posicao fixa (Mid) nas linhas do boleto.");

        var fieldMap = ExtractFieldMap(body);
        foreach (var f in fieldMap.Take(12))
            details.Add($"Campo extraido: {f}");

        var replacements = ExtractTextReplacements(body);
        if (replacements.Count > 0)
        {
            details.Add("Substituicoes de texto no boleto:");
            foreach (var r in replacements.Take(8))
                details.Add("  • " + r);
        }

        if (body.Contains("dtTrocaMensagem", StringComparison.OrdinalIgnoreCase)
            || body.Contains("msgHapvida", StringComparison.OrdinalIgnoreCase))
            details.Add("Aplica trocas de mensagem da linha 3 conforme mapa hapvida_resource.txt (original → substituto).");

        var resources = ExtractResourcePaths(body);
        if (resources.Count > 0)
        {
            details.Add("Arquivos resource (mapas auxiliares):");
            foreach (var r in resources.Take(6))
                details.Add("  • " + r);
        }

        var outputs = ExtractOutputPatterns(body);
        if (outputs.Count > 0)
            details.Add("Arquivos de saida gerados: " + string.Join(", ", outputs));

        var outputPaths = ExtractQuotedPaths(body)
            .Where(p => p.Contains("ENTRADA", StringComparison.OrdinalIgnoreCase)
                || p.Contains("PRODUCAO", StringComparison.OrdinalIgnoreCase)
                || p.Contains("PROCESSADO", StringComparison.OrdinalIgnoreCase)
                || p.Contains("ENVIOS_HAPVIDA", StringComparison.OrdinalIgnoreCase)
                || p.Contains("QRCODE", StringComparison.OrdinalIgnoreCase)
                || p.Contains("resource", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();

        foreach (var path in outputPaths)
            details.Add($"Pasta/caminho: {path}");

        if (body.Contains(".pdf", StringComparison.OrdinalIgnoreCase)
            || body.Contains("Pdf", StringComparison.OrdinalIgnoreCase)
            || body.Contains("GERAR_PDF", StringComparison.OrdinalIgnoreCase)
            || body.Contains("QRCODE", StringComparison.OrdinalIgnoreCase))
            details.Add("Gera ou manipula arquivos PDF / QRCode.");

        if (body.Contains("JSON", StringComparison.OrdinalIgnoreCase)
            || body.Contains("SendGrid", StringComparison.OrdinalIgnoreCase))
            details.Add("Envolve JSON ou integracao SendGrid (personalization / comunicado).");

        if (body.Contains("ProgressBar", StringComparison.OrdinalIgnoreCase))
            details.Add("Exibe barra de progresso durante o processamento.");

        var inlineComments = ExtractSignificantComments(body);
        foreach (var c in inlineComments.Take(8))
            details.Add($"Nota no codigo: {c}");

        var operadoras = ExtractOperadoraHints(body);
        if (operadoras.Count > 0)
            details.Add("Operadoras/planos: " + string.Join("; ", operadoras.Take(5)));

        if (depth == 0)
        {
            var internalCalls = ExtractInternalCalls(body, methodName)
                .Where(c => !c.Equals(methodName, StringComparison.OrdinalIgnoreCase))
                .Take(4)
                .ToList();

            foreach (var call in internalCalls)
            {
                if (_analyzing.Contains(call))
                    continue;

                var subBody = ExtractMethodBody(fileContent, call);
                if (subBody is null)
                    continue;

                _analyzing.Add(call);
                try
                {
                    var sub = AnalyzeBody(fileContent, className, call, subBody, fileName, depth: 1);
                    details.Add($"Subrotina `{call}()`: {TrimSummary(sub.Summary)}");
                    foreach (var d in sub.Details.Where(d => IsHighValueDetail(d)).Take(6))
                        details.Add($"  ↳ {d}");
                }
                finally
                {
                    _analyzing.Remove(call);
                }
            }

            AppendKnownSubroutineHints(methodName, body, details);
        }

        var summary = BuildSummary(methodName, xmlDoc, details);
        return new MethodAnalysis(summary, details);
    }

    private static void AppendKnownSubroutineHints(string methodName, string body, List<string> details)
    {
        if (!body.Contains("QRCODE_REAJUSTE_2026", StringComparison.OrdinalIgnoreCase))
            return;

        details.Add("Pos-processamento QRCode (QRCODE_REAJUSTE_2026):");
        details.Add("  • Apos separacao, cada arquivo em PROCESSADO\\ gera QRCode (exceto _EMAIL e .CSV).");
        details.Add("  • Conteudo QR: matricula (linha 2, pos. 18-28) + refvenc (linha 2, pos. 2-5).");
        details.Add("  • ACOMP no nome → QRCode completo (todos os boletos).");
        details.Add("  • Sigla H → Hapvida: codigos entrega 01, 99 e 07 (07 exceto TIMON/TERESINA).");
        details.Add("  • Sigla C/P/I → arquivo completo. Sigla N → NDI Minas: cod entrega ≠ 26.");
        details.Add("  • Saida: {pasta}\\QRCODE\\{arquivo}.QRCODE → PDF via HAPVIDA_QRCODE.ps com rodape de totais.");
    }

    private static bool IsHighValueDetail(string detail)
        => detail.StartsWith("Campo extraido:", StringComparison.OrdinalIgnoreCase)
           || detail.StartsWith("Substituicoes", StringComparison.OrdinalIgnoreCase)
           || detail.StartsWith("Documentacao VB", StringComparison.OrdinalIgnoreCase)
           || detail.StartsWith("  •", StringComparison.OrdinalIgnoreCase)
           || detail.StartsWith("Arquivos de saida", StringComparison.OrdinalIgnoreCase)
           || detail.StartsWith("Pos-processamento", StringComparison.OrdinalIgnoreCase)
           || detail.StartsWith("Pasta/caminho:", StringComparison.OrdinalIgnoreCase);

    private static string TrimSummary(string summary)
        => summary.Length > 180 ? summary[..177] + "..." : summary;

    private static string BuildSummary(string methodName, IReadOnlyList<string> xmlDoc, List<string> details)
    {
        if (xmlDoc.Count > 0)
        {
            var first = xmlDoc[0].TrimEnd('.');
            if (first.Length > 20)
                return first;
            if (xmlDoc.Count > 1)
                return $"{first}. {xmlDoc[1].TrimEnd('.')}.";
            return first;
        }

        var hints = new List<string>();
        if (details.Any(d => d.StartsWith("Entrada:", StringComparison.OrdinalIgnoreCase)))
            hints.Add("le arquivos do operador");
        if (details.Any(d => d.Contains("Substituicoes", StringComparison.OrdinalIgnoreCase)))
            hints.Add("aplica substituicoes de texto");
        if (details.Any(d => d.Contains("resource", StringComparison.OrdinalIgnoreCase)))
            hints.Add("usa mapas resource");
        if (details.Any(d => d.Contains("QRCode", StringComparison.OrdinalIgnoreCase)))
            hints.Add("gera QRCode/PDF");
        if (details.Any(d => d.Contains("PDF", StringComparison.OrdinalIgnoreCase)))
            hints.Add("trabalha com PDF");
        if (details.Any(d => d.Contains("posicional", StringComparison.OrdinalIgnoreCase)))
            hints.Add("processa layout posicional");

        if (hints.Count == 0)
            return $"Rotina Recupera `{methodName}` — processamento batch de arquivos texto.";

        return $"Rotina Recupera `{methodName}`: {string.Join(", ", hints)}.";
    }

    private static List<string> ExtractXmlDocLines(string[] lines, int methodLineIndex)
    {
        var docLines = new List<string>();
        for (var i = methodLineIndex - 1; i >= 0; i--)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.StartsWith("'''", StringComparison.Ordinal))
            {
                var text = CleanDocLine(trimmed[3..]);
                if (IsUsefulDocLine(text))
                    docLines.Insert(0, text);
                continue;
            }

            if (trimmed.StartsWith('\'') && !trimmed.StartsWith("'''", StringComparison.Ordinal))
            {
                var text = CleanDocLine(trimmed[1..]);
                if (IsUsefulDocLine(text))
                    docLines.Insert(0, text);
                continue;
            }

            if (string.IsNullOrWhiteSpace(trimmed))
                continue;

            break;
        }

        return docLines;
    }

    private static string CleanDocLine(string text)
    {
        text = Regex.Replace(text, @"</?\w+>", "").Trim();
        if (text.StartsWith('\''))
            text = text[1..].Trim();
        return text.Trim();
    }

    private static bool IsUsefulDocLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        if (text.Equals("summary", StringComparison.OrdinalIgnoreCase))
            return false;
        if (text.StartsWith("---", StringComparison.Ordinal))
            return false;
        return text.Length >= 8;
    }

    private static int FindMethodLineIndex(string[] lines, string methodName)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            if (Regex.IsMatch(lines[i], $@"^\s*(?:Public|Private|Friend|Protected)\s+(?:Sub|Function)\s+{Regex.Escape(methodName)}\s*\(", RegexOptions.IgnoreCase))
                return i;
        }

        return -1;
    }

    private static List<string> ExtractFieldMap(string body)
    {
        var list = new List<string>();
        var matches = Regex.Matches(body, @"(\w+)\s*=\s*Mid\s*\(\s*TXT\s*,\s*(\d+)\s*,\s*(\d+)\s*\)", RegexOptions.IgnoreCase);
        foreach (Match m in matches)
        {
            var field = m.Groups[1].Value;
            var pos = m.Groups[2].Value;
            var len = m.Groups[3].Value;
            var lineHint = GuessLineType(body, m.Index);
            list.Add($"{field} ← linha {lineHint}, posicao {pos}, tamanho {len}");
        }

        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string GuessLineType(string body, int index)
    {
        var before = body[..Math.Max(0, index)];
        var case2 = before.LastIndexOf("Case \"2\"", StringComparison.OrdinalIgnoreCase);
        var caseA = before.LastIndexOf("Case \"A\"", StringComparison.OrdinalIgnoreCase);
        var case3 = before.LastIndexOf("Case \"3\"", StringComparison.OrdinalIgnoreCase);
        var case4 = before.LastIndexOf("Case \"4\"", StringComparison.OrdinalIgnoreCase);
        var max = Math.Max(Math.Max(case2, caseA), Math.Max(case3, case4));
        if (max < 0)
            return "?";
        if (max == case2) return "2 (cabecalho boleto)";
        if (max == caseA) return "A (detalhe/cod entrega)";
        if (max == case3) return "3 (mensagens)";
        return "4 (complemento)";
    }

    private static List<string> ExtractTextReplacements(string body)
    {
        var list = new List<string>();
        var matches = Regex.Matches(body, @"\.Replace\s*\(\s*""([^""]{6,})""\s*,\s*""([^""]{6,})""\s*\)", RegexOptions.IgnoreCase);
        foreach (Match m in matches)
        {
            var from = m.Groups[1].Value;
            var to = m.Groups[2].Value;
            if (from is "vbTab" or " " or "-")
                continue;
            list.Add($"\"{Truncate(from, 70)}\" → \"{Truncate(to, 70)}\"");
        }

        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<string> ExtractResourcePaths(string body)
    {
        var list = new List<string>();
        var matches = Regex.Matches(body, @"Dim\s+(resource\w*)\s+As\s+String\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase);
        foreach (Match m in matches)
        {
            var varName = m.Groups[1].Value;
            var path = m.Groups[2].Value;
            var file = Path.GetFileName(path);
            ResourceLabels.TryGetValue(varName, out var label);
            list.Add(label is null ? $"{file} ({varName})" : $"{label} → {file}");
        }

        return list;
    }

    private static List<string> ExtractOutputPatterns(string body)
    {
        var patterns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["_ACOMP"] = "acompanhantes (_ACOMP.TXT)",
            ["_EMAIL"] = "canal e-mail (_EMAIL.TXT + RELATORIO_EMAILS_.CSV)",
            ["_NORMAIS"] = "demais usuarios (_NORMAIS)",
            ["_RETIRADOS"] = "boletos sem linha A (_RETIRADOS.TXT)",
            ["PROCESSADO"] = "pasta PROCESSADO no diretorio do arquivo",
            ["QRCODE"] = "pasta QRCODE com arquivos .QRCODE / PDF",
            ["PROCESSADO_ENVIO"] = "copia para ENVIOS_HAPVIDA\\PROCESSADO_ENVIO\\{vencimento}",
        };

        return patterns
            .Where(p => body.Contains(p.Key, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Value)
            .ToList();
    }

    private static List<string> ExtractSignificantComments(string body)
    {
        return body.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Contains('\'') && !l.TrimStart().StartsWith("'''", StringComparison.Ordinal))
            .Select(l =>
            {
                var idx = l.IndexOf('\'');
                return idx >= 0 ? l[(idx + 1)..].Trim() : "";
            })
            .Where(c => c.Length >= 20
                        && !c.StartsWith("Dim ", StringComparison.OrdinalIgnoreCase)
                        && !Regex.IsMatch(c, @"^\d+$")
                        && !c.Contains("ContarLinha"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .ToList();
    }

    private static List<string> ExtractOperadoraHints(string body)
    {
        var list = new List<string>();
        if (body.Contains("HAPVIDA ASSISTENCIA", StringComparison.OrdinalIgnoreCase))
            list.Add("Hapvida (cod. 1)");
        if (body.Contains("CENTRO CLINICO GAUCHO", StringComparison.OrdinalIgnoreCase))
            list.Add("CCG (cod. 8)");
        if (body.Contains("CLINIPAM", StringComparison.OrdinalIgnoreCase))
            list.Add("Clinipam (cod. 9)");
        if (body.Contains("NDI MINAS", StringComparison.OrdinalIgnoreCase))
            list.Add("NDI Minas (cod. 10)");
        if (body.Contains("NOTRE DAME INTERMEDICA SAUDE", StringComparison.OrdinalIgnoreCase))
            list.Add("NDI SP (cod. 14)");
        return list;
    }

    private static List<string> ExtractInternalCalls(string body, string selfMethod)
    {
        var matches = Regex.Matches(body, @"\b([A-Z][A-Z0-9_]{3,})\s*\(");
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "If", "ElseIf", "End", "Dim", "New", "With", "Try", "Catch", "While", "For", "Each",
            "Select", "Case", "Return", "Throw", "Not", "And", "Or", "Mid", "Trim", "Replace",
            "Regex", "MessageBox", "Directory", "File", "Path", "StreamReader", "StreamWriter",
            selfMethod
        };

        return matches
            .Select(m => m.Groups[1].Value)
            .Where(n => !skip.Contains(n) && !n.StartsWith("System", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<string> ExtractQuotedPaths(string body)
    {
        return Regex.Matches(body, @"""((?:\\\\|C:|D:|F:|E:)[^""]{4,})""")
            .Select(m => m.Groups[1].Value)
            .Where(s => !s.Contains('%', StringComparison.Ordinal))
            .ToList();
    }

    private static string? ExtractMethodBody(string content, string methodName)
    {
        var lines = content.Split('\n');
        var start = FindMethodLineIndex(lines, methodName);
        if (start < 0)
            return null;

        var depth = 0;
        var sb = new StringBuilder();
        for (var i = start; i < lines.Length; i++)
        {
            var line = lines[i];
            if (Regex.IsMatch(line, @"^\s*(Public|Private|Friend|Protected)\s+(?:Sub|Function)\s+", RegexOptions.IgnoreCase)
                || Regex.IsMatch(line, @"^\s*(Sub|Function)\s+", RegexOptions.IgnoreCase))
                depth++;

            if (Regex.IsMatch(line, @"^\s*End\s+(Sub|Function)", RegexOptions.IgnoreCase))
            {
                depth--;
                if (depth <= 0)
                    break;
            }

            sb.AppendLine(line);
        }

        return sb.Length == 0 ? null : sb.ToString();
    }

    private static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..max] + "...";

    private static string ReadAllText(string path)
    {
        try { return File.ReadAllText(path, Encoding.UTF8); }
        catch { return File.ReadAllText(path, Encoding.Default); }
    }

    internal sealed record MethodAnalysis(string Summary, IReadOnlyList<string> Details);
}
