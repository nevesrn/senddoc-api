using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace SendDoc.Api.Services.Expedicao;

public enum ExpedicaoProcessoKind
{
    DevolucaoEletronica,
    BoletoAcomp,
    FacCorreios,
    RetornoNotificacao
}

public sealed class ExpedicaoParsedFile
{
    public required IReadOnlyList<IReadOnlyDictionary<string, string?>> Rows { get; init; }
    public int Skipped { get; init; }
}

public static class ExpedicaoArquivoParser
{
    private const int MaxRows = 200_000;

    private static readonly (string Key, string[] Aliases, int Max)[] DevolucaoFields =
    [
        ("Identificador", ["IDENTIFICADOR"], 80),
        ("Cliente", ["CLIENTE"], 200),
        ("Contrato", ["CONTRATO"], 40),
        ("Endereco", ["ENDERECO"], 300),
        ("Bairro", ["BAIRRO"], 160),
        ("Cep", ["CEP"], 20),
        ("Cidade", ["CIDADE"], 120),
        ("Uf", ["UF"], 8),
        ("DataVencimento", ["DATA DE VENCIMENTO", "VENCIMENTO"], 20),
        ("MotivoDevolucao", ["MOTIVO DE DEVOLUCAO", "MOTIVO DEVOLUCAO"], 160),
        ("UsuarioInclusao", ["USUARIO DE INCLUSAO", "USUARIO INCLUSAO"], 80),
        ("DataInclusao", ["DATA DE INCLUSAO", "DATA INCLUSAO"], 20)
    ];

    private static readonly (string Key, string[] Aliases, int Max)[] BoletoFields =
    [
        ("QrCodeBoleto", ["QR CODE BOLETO", "QRCODE BOLETO", "QR CODE"], 40),
        ("Contrato", ["CONTRATO"], 40),
        ("Beneficiario", ["BENEFICIARIO"], 200),
        ("Endereco", ["ENDERECO"], 300),
        ("Bairro", ["BAIRRO"], 160),
        ("Cidade", ["CIDADE"], 120),
        ("Uf", ["UF"], 8),
        ("Cep", ["CEP"], 20),
        ("FaixaRegistro", ["FAIXA REGISTRO", "FAIXA DE REGISTRO"], 40),
        ("MesReferencia", ["MES REFERENCIA", "MES DE REFERENCIA"], 20),
        ("DataPostagemFisica", ["DATA POSTAGEM FISICA", "DATA DE POSTAGEM FISICA", "DATA POSTAGEM", "POSTAGEM"], 20),
        ("ListaPostagem", ["LISTA DE POSTAGEM", "LISTA POSTAGEM", "LISTA"], 40)
    ];

    private static readonly (string Key, string[] Aliases, int Max)[] BoletoOptionalFields =
    [
        ("Arquivo", ["ARQUIVO"], 120)
    ];

    private static readonly (string Key, string[] Aliases, int Max)[] FacFields =
    [
        ("Contrato", ["CONTRATO"], 40),
        ("CartaoPostagem", ["N CARTAO DE POSTAGEM", "CARTAO DE POSTAGEM", "NUMERO CARTAO DE POSTAGEM", "NO CARTAO DE POSTAGEM"], 30),
        ("Vencimento", ["VENCIMENTO"], 20),
        ("Operadora", ["OPERADORA", "CLIENTE"], 80),
        ("ArquivoEntrada", ["ARQUIVO DE ENTRADA", "ARQUIVO"], 260),
        ("Lote", ["LOTE"], 40),
        ("DataPostagem", ["DT. POSTAGEM", "DT POSTAGEM", "DATA DE POSTAGEM", "DATA POSTAGEM", "POSTAGEM"], 20),
        ("QtdLocal", ["LOCAL"], 20),
        ("QtdEstadual", ["ESTADUAL"], 20),
        ("QtdNacional", ["NACIONAL"], 20),
        ("TotalGeral", ["TOTAL GERAL"], 20)
    ];

    private static readonly (string Key, string[] Aliases, int Max)[] RetornoNotificacaoFields =
    [
        ("SituacaoPlanilha", ["SITUACAO"], 40),
        ("DataSituacao", ["DATA DA SITUACAO"], 20),
        ("ArquivoOrigem", ["ARQUIVO"], 80),
        ("DataArquivo", ["DATA DO ARQUIVO"], 20),
        ("Notificacao", ["NOTIFICACAO"], 20),
        ("NumeroCarteira", ["NUMERO DA CARTEIRA"], 40),
        ("Nome", ["NOME"], 200),
        ("Endereco", ["ENDERECO"], 300),
        ("Bairro", ["BAIRRO"], 160),
        ("Cidade", ["CIDADE"], 120),
        ("Uf", ["UF"], 8),
        ("Cep", ["CEP"], 20),
        ("Ar", ["AR"], 20),
        ("Filial", ["FILIAL"], 20)
    ];

    private static readonly (string Key, string[] Aliases, int Max)[] FacOptionalFields =
    [
        ("Status", ["STATUS"], 40)
    ];

    public static ExpedicaoParsedFile Parse(byte[] content, ExpedicaoProcessoKind kind)
    {
        if (content.Length == 0)
            throw new InvalidDataException("Arquivo vazio.");

        var text = Materialize(content);
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var headerIndex = -1;
        string? headerLine = null;
        for (var i = 0; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
                continue;
            headerIndex = i;
            headerLine = lines[i];
            break;
        }

        if (headerLine is null)
            throw new InvalidDataException("Arquivo sem cabecalho.");

        var separator = DetectSeparator(headerLine);
        var headerCells = Split(headerLine, separator);
        var headerMap = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < headerCells.Length; i++)
        {
            var name = Normalize(headerCells[i]);
            if (name.Length == 0 || headerMap.ContainsKey(name))
                continue;
            headerMap[name] = i;
        }

        var fields = kind switch
        {
            ExpedicaoProcessoKind.DevolucaoEletronica => DevolucaoFields,
            ExpedicaoProcessoKind.BoletoAcomp => BoletoFields,
            ExpedicaoProcessoKind.RetornoNotificacao => RetornoNotificacaoFields,
            _ => FacFields
        };
        var missing = new List<string>();
        var indexes = new (string Key, int Index, int Max)[fields.Length];
        for (var i = 0; i < fields.Length; i++)
        {
            var found = -1;
            foreach (var alias in fields[i].Aliases)
            {
                if (headerMap.TryGetValue(alias, out var idx))
                {
                    found = idx;
                    break;
                }
            }

            if (found < 0)
                missing.Add(fields[i].Aliases[0]);
            indexes[i] = (fields[i].Key, found, fields[i].Max);
        }

        if (missing.Count > 0)
        {
            var processo = kind switch
            {
                ExpedicaoProcessoKind.DevolucaoEletronica => "Devolucao eletronica",
                ExpedicaoProcessoKind.BoletoAcomp => "Boleto Acomp",
                ExpedicaoProcessoKind.RetornoNotificacao => "Retorno Notificacao",
                _ => "Monitoramento Fac Correios"
            };
            throw new InvalidDataException(
                $"Cabecalho nao reconhecido para {processo}. Faltam: {string.Join(", ", missing)}.");
        }

        if (kind == ExpedicaoProcessoKind.BoletoAcomp)
        {
            var withOptional = new (string Key, int Index, int Max)[indexes.Length + BoletoOptionalFields.Length];
            Array.Copy(indexes, withOptional, indexes.Length);
            for (var i = 0; i < BoletoOptionalFields.Length; i++)
            {
                var found = -1;
                foreach (var alias in BoletoOptionalFields[i].Aliases)
                {
                    if (headerMap.TryGetValue(alias, out var idx))
                    {
                        found = idx;
                        break;
                    }
                }

                withOptional[indexes.Length + i] = (BoletoOptionalFields[i].Key, found, BoletoOptionalFields[i].Max);
            }

            indexes = withOptional;
        }

        if (kind == ExpedicaoProcessoKind.FacCorreios)
            indexes = WithOptional(indexes, headerMap, FacOptionalFields);

        var identityKeys = kind switch
        {
            ExpedicaoProcessoKind.DevolucaoEletronica => new[] { "Cliente", "Contrato", "Identificador" },
            ExpedicaoProcessoKind.BoletoAcomp => new[] { "Beneficiario", "Contrato", "QrCodeBoleto" },
            ExpedicaoProcessoKind.RetornoNotificacao => new[] { "Notificacao" },
            _ => new[] { "Contrato", "Operadora", "Lote" }
        };

        var rows = new List<Dictionary<string, string?>>();
        var skipped = 0;
        for (var lineNo = headerIndex + 1; lineNo < lines.Length; lineNo++)
        {
            if (string.IsNullOrWhiteSpace(lines[lineNo]))
            {
                skipped++;
                continue;
            }

            var cells = Split(lines[lineNo], separator);
            var row = new Dictionary<string, string?>(StringComparer.Ordinal);
            var anyIdentity = false;
            foreach (var (key, index, max) in indexes)
            {
                var raw = index >= 0 && index < cells.Length ? Clip(cells[index], max) : null;
                row[key] = raw;
                if (raw is not null && identityKeys.Contains(key))
                    anyIdentity = true;
            }

            if (!anyIdentity)
            {
                skipped++;
                continue;
            }

            if (rows.Count >= MaxRows)
                throw new InvalidDataException($"Arquivo excede {MaxRows:N0} clientes.");

            rows.Add(row);
        }

        if (rows.Count == 0)
            throw new InvalidDataException("Nenhuma linha de cliente encontrada.");

        return new ExpedicaoParsedFile { Rows = rows, Skipped = skipped };
    }

    public static string Decode(byte[] content)
    {
        if (content.Length >= 3 && content[0] == 0xEF && content[1] == 0xBB && content[2] == 0xBF)
            return Encoding.UTF8.GetString(content, 3, content.Length - 3);

        try
        {
            var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return utf8.GetString(content);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding("iso-8859-1").GetString(content);
        }
    }

    private static char DetectSeparator(string header)
    {
        var semi = header.Count(c => c == ';');
        var tab = header.Count(c => c == '\t');
        var comma = header.Count(c => c == ',');
        if (semi >= tab && semi >= comma && semi > 0)
            return ';';
        if (tab >= comma && tab > 0)
            return '\t';
        return ',';
    }

    private static string[] Split(string line, char separator)
    {
        var cells = line.Split(separator);
        for (var i = 0; i < cells.Length; i++)
        {
            var value = cells[i].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
                value = value[1..^1].Replace("\"\"", "\"").Trim();
            cells[i] = value;
        }

        return cells;
    }

    public static string Normalize(string value)
    {
        var trimmed = value.Trim().Replace('_', ' ').Replace('º', ' ').Replace('°', ' ').Replace('ª', ' ');
        var decomposed = trimmed.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                sb.Append(ch);
        }

        var text = sb.ToString().Normalize(NormalizationForm.FormC).ToUpperInvariant();
        while (text.Contains("  ", StringComparison.Ordinal))
            text = text.Replace("  ", " ", StringComparison.Ordinal);
        return text.Trim();
    }

    private static string? Clip(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    private static (string Key, int Index, int Max)[] WithOptional(
        (string Key, int Index, int Max)[] indexes,
        Dictionary<string, int> headerMap,
        (string Key, string[] Aliases, int Max)[] optional)
    {
        var withOptional = new (string Key, int Index, int Max)[indexes.Length + optional.Length];
        Array.Copy(indexes, withOptional, indexes.Length);
        for (var i = 0; i < optional.Length; i++)
        {
            var found = -1;
            foreach (var alias in optional[i].Aliases)
            {
                if (headerMap.TryGetValue(alias, out var idx))
                {
                    found = idx;
                    break;
                }
            }

            withOptional[indexes.Length + i] = (optional[i].Key, found, optional[i].Max);
        }

        return withOptional;
    }

    private static string Materialize(byte[] content)
    {
        if (content.Length >= 8
            && content[0] == 0xD0 && content[1] == 0xCF && content[2] == 0x11 && content[3] == 0xE0)
            throw new InvalidDataException("Arquivo .xls antigo. Salve como .xlsx ou .csv.");

        if (content.Length >= 2 && content[0] == 0x50 && content[1] == 0x4B)
            return XlsxFirstSheet(content);

        return Decode(content);
    }

    private static string XlsxFirstSheet(byte[] content)
    {
        using var zip = new ZipArchive(new MemoryStream(content), ZipArchiveMode.Read, leaveOpen: false);
        var shared = new List<string>();
        var sharedEntry = zip.GetEntry("xl/sharedStrings.xml");
        if (sharedEntry is not null)
        {
            using var sharedStream = sharedEntry.Open();
            var sharedDoc = XDocument.Load(sharedStream);
            var ns = sharedDoc.Root?.Name.Namespace ?? XNamespace.None;
            foreach (var item in sharedDoc.Descendants(ns + "si"))
                shared.Add(string.Concat(item.Descendants(ns + "t").Select(node => node.Value)));
        }

        var sheet = zip.GetEntry("xl/worksheets/sheet1.xml")
            ?? zip.Entries.FirstOrDefault(entry =>
                entry.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase)
                && entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
        if (sheet is null)
            throw new InvalidDataException("Planilha Excel sem aba de dados.");

        using var sheetStream = sheet.Open();
        var doc = XDocument.Load(sheetStream);
        var sheetNs = doc.Root?.Name.Namespace ?? XNamespace.None;
        var lines = new List<string>();
        foreach (var row in doc.Descendants(sheetNs + "row"))
        {
            var cells = new SortedDictionary<int, string>();
            foreach (var cell in row.Elements(sheetNs + "c"))
            {
                var reference = (string?)cell.Attribute("r") ?? "";
                var column = ColumnIndex(reference);
                if (column < 0)
                    continue;
                var type = (string?)cell.Attribute("t");
                string value;
                if (type == "s")
                {
                    value = int.TryParse(cell.Element(sheetNs + "v")?.Value, out var index) && index >= 0 && index < shared.Count
                        ? shared[index]
                        : "";
                }
                else if (type == "inlineStr")
                {
                    value = string.Concat(cell.Descendants(sheetNs + "t").Select(node => node.Value));
                }
                else
                {
                    value = cell.Element(sheetNs + "v")?.Value ?? "";
                }

                cells[column] = value;
            }

            if (cells.Count == 0)
            {
                lines.Add("");
                continue;
            }

            var last = cells.Keys.Max();
            var parts = new string[last + 1];
            for (var i = 0; i <= last; i++)
                parts[i] = cells.TryGetValue(i, out var text) ? CsvCell(text) : "";
            lines.Add(string.Join(';', parts));
        }

        if (lines.Count == 0)
            throw new InvalidDataException("Planilha Excel vazia.");

        return string.Join('\n', lines);
    }

    private static int ColumnIndex(string reference)
    {
        var index = 0;
        var found = false;
        foreach (var ch in reference)
        {
            if (ch is >= 'A' and <= 'Z')
            {
                index = index * 26 + (ch - 'A' + 1);
                found = true;
            }
            else if (ch is >= 'a' and <= 'z')
            {
                index = index * 26 + (ch - 'a' + 1);
                found = true;
            }
            else
            {
                break;
            }
        }

        return found ? index - 1 : -1;
    }

    private static string CsvCell(string value)
    {
        if (value.Contains(';') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        return value;
    }
}
