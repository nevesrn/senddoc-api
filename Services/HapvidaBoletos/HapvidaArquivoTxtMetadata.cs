using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.SqlClient;

namespace SendDoc.Api.Services.HapvidaBoletos;

public static class HapvidaArquivoTxtMetadata
{
    private const int EmailFieldStartIndex = 2;
    private const int EmailFieldLength = 60;

    public sealed record Result(
        DateTime? DtVencimento,
        int QtdRegistros,
        bool? TemEmailLinha11,
        bool? TemEnvioS = null,
        bool? TemEnvioN = null,
        int QtdEnvioS = 0,
        int QtdEnvioN = 0);

    public static Result ReadFromFile(string? caminho)
    {
        caminho = ResolveReadablePath(caminho);
        if (string.IsNullOrWhiteSpace(caminho) || !File.Exists(caminho))
            return new Result(null, 0, null);

        try
        {
            if (caminho.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                return ReadZip(caminho);
            return LooksLikePjFormat(caminho) ? ReadPj(caminho) : ReadPf(caminho);
        }
        catch
        {
            return new Result(null, 0, null);
        }
    }

    private static bool LooksLikePjFormat(string caminho)
    {
        var nome = Path.GetFileName(caminho) ?? "";
        if (nome.StartsWith("I.FE", StringComparison.OrdinalIgnoreCase)
            || nome.IndexOf("BE.EM", StringComparison.OrdinalIgnoreCase) >= 0)
            return true;

        foreach (var linha in File.ReadLines(caminho).Take(20))
        {
            if (string.IsNullOrWhiteSpace(linha)) continue;
            if (linha.Contains(';')) return true;
        }

        return false;
    }

    private static Result ReadZip(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.Entries.FirstOrDefault(e =>
            !string.IsNullOrEmpty(e.Name)
            && e.Name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase));
        if (entry is null) return new Result(null, 0, null);

        var tmp = Path.Combine(Path.GetTempPath(), "hapvida-meta-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            entry.ExtractToFile(tmp, true);
            return LooksLikePjFormat(tmp) ? ReadPj(tmp) : ReadPf(tmp);
        }
        finally
        {
            try { File.Delete(tmp); } catch { /* ignore */ }
        }
    }

    private static Result ReadPf(string caminho)
    {
        DateTime? venc = null;
        var qtd = 0;
        foreach (var linha in File.ReadLines(caminho))
        {
            if (string.IsNullOrWhiteSpace(linha) || linha.Length < 1) continue;
            if (linha[0] != '2') continue;

            qtd++;
            if (venc is not null || linha.Length < 9) continue;

            var raw = Regex.Replace(linha.Substring(1, 8), @"\D", "");
            if (raw.Length != 8) continue;

            if (DateTime.TryParseExact(raw, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
                || DateTime.TryParseExact(raw, "ddMMyyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
                venc = dt.Date;
        }

        var canal = ScanLinha11Pf(caminho);
        return new Result(venc, qtd, canal.TemEmail, canal.TemS, canal.TemN, canal.QtdS, canal.QtdN);
    }

    /// <summary>
    /// PJ coletivo: linha 11 separada por ponto e virgula. Campo 4 e o tipo.
    /// N = so e-mail. S = e-mail e impresso.
    /// </summary>
    private static (bool? TemS, bool? TemN, int QtdS, int QtdN) ScanLinha11Pj(string caminho)
    {
        var any = false;
        var qtdS = 0;
        var qtdN = 0;
        foreach (var linha in File.ReadLines(caminho))
        {
            if (string.IsNullOrWhiteSpace(linha) || !linha.StartsWith("11;", StringComparison.Ordinal))
                continue;
            any = true;
            var parts = linha.Split(';');
            if (parts.Length < 4) continue;
            var sn = parts[3].Trim().ToUpperInvariant();
            if (sn == "S") qtdS++;
            else if (sn == "N") qtdN++;
        }

        if (!any) return (null, null, 0, 0);
        return (qtdS > 0, qtdN > 0, qtdS, qtdN);
    }

    private static Result ReadPj(string caminho)
    {
        DateTime? venc = null;
        var qtd = 0;
        foreach (var linha in File.ReadLines(caminho))
        {
            if (string.IsNullOrWhiteSpace(linha)) continue;
            if (!linha.StartsWith("02;", StringComparison.Ordinal)) continue;

            qtd++;
            if (venc is not null) continue;
            venc = ParseVencimentoLinhaPj(linha);
        }

        var canal = ScanLinha11Pj(caminho);
        return new Result(venc, qtd, null, canal.TemS, canal.TemN, canal.QtdS, canal.QtdN);
    }

    /// <summary>Layout 02; campo 10 (0-based) = vencimento do titulo; campo 13 = competencia/ref.</summary>
    private static DateTime? ParseVencimentoLinhaPj(string linha)
    {
        var fields = linha.Split(';');
        foreach (var idx in new[] { 10, 13 })
        {
            if (fields.Length > idx && TryParseDataPj(fields[idx], out var dt))
                return dt;
        }

        foreach (var field in fields)
        {
            if (TryParseDataPj(field, out var dt))
                return dt;
        }

        return null;
    }

    private static bool TryParseDataPj(string raw, out DateTime dt)
    {
        dt = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (DateTime.TryParseExact(s, "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt)
            || DateTime.TryParseExact(s, "dd-MM-yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt)
            || DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
        {
            dt = dt.Date;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Canal 11: e-mail (cols 3-62) e S/N na coluna 78 (1-based), igual
    /// <c>ClsHapvida_Email.ResolverTipoEnvio</c>. S = só e-mail; N = carta+e-mail na produção,
    /// mas o teste de gráfica do lote 100% N é só impresso.
    /// </summary>
    private static (bool? TemEmail, bool? TemS, bool? TemN, int QtdS, int QtdN) ScanLinha11Pf(string caminho)
    {
        var anyLine11 = false;
        var anyEmail = false;
        var qtdS = 0;
        var qtdN = 0;
        var waitingEmailLine = false;

        foreach (var linha in File.ReadLines(caminho))
        {
            if (string.IsNullOrWhiteSpace(linha)) continue;

            if (linha[0] == '2')
            {
                waitingEmailLine = true;
                continue;
            }

            if (!waitingEmailLine || !linha.StartsWith("11", StringComparison.Ordinal))
                continue;

            anyLine11 = true;
            waitingEmailLine = false;
            if (Linha11TemEmail(linha))
                anyEmail = true;

            if (linha.Length >= 78)
            {
                var sn = char.ToUpperInvariant(linha[77]);
                if (sn == 'S') qtdS++;
                else if (sn == 'N') qtdN++;
            }
        }

        if (!anyLine11)
            return (null, null, null, 0, 0);

        return (anyEmail, qtdS > 0, qtdN > 0, qtdS, qtdN);
    }

    private static bool Linha11TemEmail(string linha)
    {
        if (linha.Length <= EmailFieldStartIndex) return false;
        var end = Math.Min(linha.Length, EmailFieldStartIndex + EmailFieldLength);
        var field = linha.Substring(EmailFieldStartIndex, end - EmailFieldStartIndex).Trim();
        return field.Contains('@');
    }

    public static async Task RecalcularRemessaAsync(SqlConnection cn, long remessaId)
    {
        await cn.ExecuteAsync(@"
UPDATE dbo.Hapvida_Remessa_Aprovacao
   SET DtVencimento = (
           SELECT MIN(a.DtVencimento)
             FROM dbo.Hapvida_Remessa_Arquivo a
            WHERE a.RemessaId = @id AND a.DtVencimento IS NOT NULL
       ),
       QtdRegistros = (
           SELECT SUM(COALESCE(a.QtdRegistros, 0))
             FROM dbo.Hapvida_Remessa_Arquivo a
            WHERE a.RemessaId = @id
       )
 WHERE Id = @id", new { id = remessaId });
    }

    public static async Task EnriquecerRemessaAsync(SqlConnection cn, long remessaId, CancellationToken ct = default)
    {
        var arquivos = (await cn.QueryAsync<(long Id, string? Caminho)>(@"
SELECT Id, CaminhoArquivo FROM dbo.Hapvida_Remessa_Arquivo WHERE RemessaId = @id",
            new { id = remessaId })).ToList();

        var changed = false;
        foreach (var arq in arquivos)
        {
            var meta = ReadFromFile(arq.Caminho);
            if (meta.QtdRegistros <= 0 && meta.DtVencimento is null && meta.TemEnvioS is null && meta.TemEnvioN is null)
                continue;

            await cn.ExecuteAsync(@"
UPDATE dbo.Hapvida_Remessa_Arquivo
   SET DtVencimento = COALESCE(@venc, DtVencimento),
       QtdRegistros = CASE WHEN @qtd > 0 THEN @qtd ELSE QtdRegistros END,
       QtdEnvioS = CASE WHEN @temCanal = 1 THEN @qtdS ELSE QtdEnvioS END,
       QtdEnvioN = CASE WHEN @temCanal = 1 THEN @qtdN ELSE QtdEnvioN END
 WHERE Id = @id", new
            {
                id = arq.Id,
                venc = meta.DtVencimento,
                qtd = meta.QtdRegistros,
                temCanal = meta.TemEnvioS.HasValue || meta.TemEnvioN.HasValue ? 1 : 0,
                qtdS = meta.QtdEnvioS,
                qtdN = meta.QtdEnvioN
            });
            changed = true;
        }

        if (changed)
            await RecalcularRemessaAsync(cn, remessaId);
    }

    internal static string? ResolveReadablePath(string? caminho)
    {
        if (string.IsNullOrWhiteSpace(caminho)) return null;
        foreach (var p in TentativasCaminho(caminho.Trim()))
        {
            if (!File.Exists(p)) continue;
            if (p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                var txt = Path.ChangeExtension(p, ".TXT");
                if (File.Exists(txt)) return txt;
            }
            return p;
        }
        return null;
    }

    internal static IEnumerable<string> TentativasCaminho(string caminho)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in TentativasCaminhoBase(caminho))
        {
            if (!seen.Add(p)) continue;
            yield return p;
            foreach (var alt in AlternativasColetivo(p))
            {
                if (seen.Add(alt)) yield return alt;
            }
        }
    }

    private static IEnumerable<string> TentativasCaminhoBase(string caminho)
    {
        caminho = caminho.Replace('/', '\\');
        yield return caminho;
        if (!caminho.EndsWith(".TXT", StringComparison.OrdinalIgnoreCase))
            yield return caminho + ".TXT";
        if (caminho.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            yield return Path.ChangeExtension(caminho, ".TXT");

        foreach (var (from, to) in MapeamentosEntrada())
        {
            if (!caminho.StartsWith(from, StringComparison.OrdinalIgnoreCase)) continue;
            var tail = caminho[from.Length..];
            yield return to + tail;
        }
    }

    private static IEnumerable<string> AlternativasColetivo(string caminho)
    {
        var dir = Path.GetDirectoryName(caminho);
        var file = Path.GetFileName(caminho);
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(file)) yield break;
        if (dir.Contains(@"\Email\", StringComparison.OrdinalIgnoreCase)
            || dir.Contains(@"\Impressao\", StringComparison.OrdinalIgnoreCase)
            || dir.Contains(@"\Impresso\", StringComparison.OrdinalIgnoreCase)
            || dir.Contains(@"\Zipados\", StringComparison.OrdinalIgnoreCase))
            yield break;
        if (!dir.Contains(@"\Coletivo\", StringComparison.OrdinalIgnoreCase)) yield break;

        foreach (var sub in new[] { "Email", "Impressao", "Impresso", "Zipados" })
            yield return Path.Combine(dir, sub, file);
    }

    private static IEnumerable<(string From, string To)> MapeamentosEntrada()
    {
        const string unc115 = @"\\192.168.18.115\entrada2\";
        const string unc101e = @"\\192.168.18.101\e$\ENTRADA\";
        const string unc101eShare = @"\\192.168.18.101\e\ENTRADA\";
        const string downloads101 = @"ENVIOS_HAPVIDA\DOWNLOADS\";

        // SRV-115 (legado) — download/notificacao ainda no F:
        yield return (@"F:\ENTRADA\", unc115);
        yield return (@"f:\entrada\", unc115);
        yield return (@"F:\ENTRADA\ENVIOS_HAPVIDA\Downloads\", unc115 + @"ENVIOS_HAPVIDA\DOWNLOADS\");
        yield return (@"F:\ENTRADA\ENVIOS_HAPVIDA\DOWNLOADS\", unc115 + @"ENVIOS_HAPVIDA\DOWNLOADS\");

        // SRV-101 — Downloads\\Notificacao no volume E: (share \\101\e ou e$)
        yield return (@"E:\ENTRADA\ENVIOS_HAPVIDA\Downloads\", unc101e + downloads101);
        yield return (@"E:\ENTRADA\ENVIOS_HAPVIDA\DOWNLOADS\", unc101e + downloads101);
        yield return (unc101eShare + downloads101, unc101e + downloads101);
        yield return (@"\\192.168.18.101\ENTRADA\ENVIOS_HAPVIDA\Downloads\", unc101e + downloads101);
        yield return (@"\\192.168.18.101\ENTRADA\ENVIOS_HAPVIDA\DOWNLOADS\", unc101e + downloads101);

        // SRV-101 — processamento (ENTRADA_NOTIFICACAO, console) no C:
        const string unc101c = @"\\192.168.18.101\c$\ENTRADA\";
        yield return (@"C:\ENTRADA\", unc101c);
    }
}
