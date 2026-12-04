using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace NotificacaoCertificadoBatch;

internal static class CertificadoAudit
{
    private static readonly HashSet<string> CertEvents = new(StringComparer.OrdinalIgnoreCase)
        { "delivered", "open", "click" };

    private static readonly Dictionary<int, string> StatusLabel = new()
    {
        [0] = "standby",
        [11] = "processed",
        [12] = "delivered",
        [13] = "click",
        [14] = "open",
        [23] = "dropped"
    };

    public static async Task<int> RunAsync(
        IConfiguration cfg,
        string csvPath,
        string jsonDir,
        string outCsvPath,
        CancellationToken ct)
    {
        var rows = ReadCsv(csvPath).ToList();
        var skipSql = Environment.GetEnvironmentVariable("AUDIT_SKIP_SQL") == "1";
        var sqlByXId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (!skipSql)
        {
            var cs = cfg.GetConnectionString("DefaultConnection");
            if (!string.IsNullOrWhiteSpace(cs))
            {
                try
                {
                    await using var cn = new SqlConnection(cs);
                    await cn.OpenAsync(ct);
                    sqlByXId = await LoadAllStatusesAsync(cn,
                        rows.Select(r => "N" + r.Nu.Trim().TrimStart('N', 'n')).Distinct(StringComparer.OrdinalIgnoreCase), ct);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[audit] SQL indisponivel ou timeout: {ex.Message}. Planilha so com JSON.");
                }
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine("Nu,PodeCertificadoAgora,PodeAposSyncBlob,EventosCertificaveis,OutrosEventosJson,JsonLocal,CarimboJson,SqlStatusEnvio,SqlStatusCodigo,MotivoSeNao,AcaoSugerida,Correcao");

        var simAgora = 0;
        var simApos = 0;
        foreach (var row in rows.OrderBy(r => r.Nu, StringComparer.Ordinal))
        {
            var nu = row.Nu.Trim();
            var xId = "N" + nu.TrimStart('N', 'n');
            var jsonPath = Path.Combine(jsonDir, $"N{nu}.json");
            var exists = File.Exists(jsonPath);
            var (certEv, outrosEv, carimbo) = exists ? ParseJsonEvents(jsonPath) : ([], [], "");

            sqlByXId.TryGetValue(xId, out var sqlCode);

            var sqlLabel = StatusLabel.TryGetValue(sqlCode, out var sl) ? sl : (sqlCode == 0 ? "sem_registro" : $"cod_{sqlCode}");

            var agora = certEv.Count > 0;
            var aposSync = agora || sqlCode is 12 or 13 or 14;

            if (agora) simAgora++;
            if (aposSync) simApos++;

            var motivo = agora ? "" : BuildMotivo(nu, exists, certEv, outrosEv, sqlCode);
            var acao = aposSync
                ? (agora ? "Gerar certificado (batch ou API POST /api/notificacoes/certificado)" : "Sync blob/SQL depois gerar certificado")
                : "Nao gerar certificado de entrega";
            var correcao = BuildCorrecao(agora, exists, outrosEv, sqlCode);

            sb.AppendLine(string.Join(",",
                Csv(nu),
                Csv(agora ? "Sim" : "Nao"),
                Csv(aposSync ? "Sim" : "Nao"),
                Csv(string.Join("; ", certEv)),
                Csv(string.Join("; ", outrosEv)),
                Csv(exists ? "ok" : "ausente"),
                Csv(carimbo),
                Csv(sqlLabel),
                Csv(sqlCode.ToString(CultureInfo.InvariantCulture)),
                Csv(motivo),
                Csv(acao),
                Csv(correcao)));
        }

        await File.WriteAllTextAsync(outCsvPath, sb.ToString(), new UTF8Encoding(true), ct);
        Console.WriteLine($"Planilha: {outCsvPath}");
        Console.WriteLine($"Total: {rows.Count} | Certificavel agora (JSON): {simAgora} | Certificavel apos sync (JSON ou SQL 12/13/14): {simApos} | Nao certificavel: {rows.Count - simApos}");
        return 0;
    }

    private static string BuildMotivo(string nu, bool exists, List<string> certEv, List<string> outrosEv, int sqlCode)
    {
        if (certEv.Count > 0) return "";
        var parts = new List<string>();
        if (!exists)
            parts.Add($"JSON local ausente (N{nu}.json); CertificateService nao tem eventos.");
        if (outrosEv.Contains("bounce", StringComparer.OrdinalIgnoreCase))
            parts.Add("SendGrid: bounce (e-mail nao entregue).");
        if (outrosEv.Contains("dropped", StringComparer.OrdinalIgnoreCase))
            parts.Add("SendGrid: dropped (mensagem descartada).");
        if (outrosEv.Contains("deferred", StringComparer.OrdinalIgnoreCase))
            parts.Add("Apenas deferred, sem delivered/open/click.");
        if (outrosEv.Count == 0 && exists)
            parts.Add("Eventos vazios no JSON (JOIN/webhook desatualizado ou envio sem retorno).");
        else if (outrosEv.Contains("processed") && !outrosEv.Any(e => CertEvents.Contains(e)))
            parts.Add("Somente processed, sem prova de entrega no JSON.");

        parts.Add(sqlCode switch
        {
            12 or 13 or 14 => "SQL ja marca entrega (12/13/14); JSON pode ser corrigido com --sync-blob.",
            23 => "SQL: dropped (23).",
            11 => "SQL: processed (11), entrega nao confirmada.",
            0 => "Sem registro ou standby (0) em Emails.",
            _ => sqlCode > 0 ? $"SQL status {sqlCode}." : ""
        });

        return string.Join(" ", parts.Where(p => p.Length > 0));
    }

    private static string BuildCorrecao(bool agora, bool exists, List<string> outrosEv, int sqlCode)
    {
        if (agora) return "";
        if (!exists) return "Localizar JSON no blob NOTIFICACAO ou validar numero/remessa.";
        if (sqlCode is 12 or 13 or 14) return "dotnet run -- --audit ... ; dotnet run -- --sync-blob --csv ... depois gerar PDF.";
        if (outrosEv.Contains("bounce", StringComparer.OrdinalIgnoreCase) ||
            outrosEv.Contains("dropped", StringComparer.OrdinalIgnoreCase))
            return "Sem remedio para certificado de entrega; avaliar carta IN11 ou outro canal.";
        return "Investigar webhook SendGrid / SendGridJsonJoinUpdater.";
    }

    private static (List<string> cert, List<string> outros, string carimbo) ParseJsonEvents(string path)
    {
        var cert = new List<string>();
        var outros = new List<string>();
        var carimbo = "";
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("timestamp", out var ts) &&
                ts.TryGetProperty("timestamp", out var tStr))
                carimbo = tStr.GetString() ?? "";

            if (!doc.RootElement.TryGetProperty("eventos", out var arr) ||
                arr.ValueKind != System.Text.Json.JsonValueKind.Array)
                return (cert, outros, carimbo);

            foreach (var e in arr.EnumerateArray())
            {
                var ev = e.TryGetProperty("event", out var p) ? p.GetString()?.ToLowerInvariant() : null;
                if (string.IsNullOrEmpty(ev)) continue;
                if (CertEvents.Contains(ev))
                {
                    if (!cert.Contains(ev)) cert.Add(ev);
                }
                else if (!outros.Contains(ev)) outros.Add(ev);
            }
        }
        catch { }
        return (cert, outros, carimbo);
    }

    private static async Task<Dictionary<string, int>> LoadAllStatusesAsync(
        SqlConnection cn,
        IEnumerable<string> xIds,
        CancellationToken ct)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var list = xIds.ToList();
        if (list.Count == 0) return map;

        const int chunk = 50;
        for (var i = 0; i < list.Count; i += chunk)
        {
            var slice = list.Skip(i).Take(chunk).ToList();
            var paramNames = slice.Select((_, j) => "@p" + j).ToList();
            var union = string.Join(" UNION ALL ", paramNames.Select(p => $"SELECT {p}"));
            var sql = $@"
WITH v(X_Id_Message) AS ({union}),
ranked AS (
    SELECT e.X_Id_Message, e.StatusEnvio,
           ROW_NUMBER() OVER (PARTITION BY e.X_Id_Message ORDER BY e.dtEnvio DESC) AS rn
    FROM dbo.Emails e WITH (NOLOCK)
    INNER JOIN v ON e.X_Id_Message = v.X_Id_Message
)
SELECT X_Id_Message, StatusEnvio FROM ranked WHERE rn = 1";
            await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 120 };
            for (var j = 0; j < slice.Count; j++)
                cmd.Parameters.AddWithValue(paramNames[j], slice[j]);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var id = r.IsDBNull(0) ? null : r.GetString(0);
                if (string.IsNullOrWhiteSpace(id)) continue;
                var status = r.IsDBNull(1) ? 0 : Convert.ToInt32(r.GetValue(1), CultureInfo.InvariantCulture);
                map[id.Trim()] = status;
            }
        }

        return map;
    }

    private static string Csv(string? s)
    {
        s ??= "";
        if (s.Contains('"') || s.Contains(',') || s.Contains('\n') || s.Contains('\r'))
            return "\"" + s.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        return s;
    }

    private static IEnumerable<CsvRow> ReadCsv(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("CSV nao encontrado", path);
        var lines = File.ReadAllLines(path, Encoding.UTF8);
        if (lines.Length < 2) yield break;
        for (var i = 1; i < lines.Length; i++)
        {
            var parts = ParseCsvLine(lines[i]);
            if (parts.Count < 1 || string.IsNullOrWhiteSpace(parts[0])) continue;
            yield return new CsvRow(parts[0], parts.Count > 1 ? parts[1] : "", parts.Count > 2 ? parts[2] : "", parts.Count > 3 ? parts[3] : "");
        }
    }

    private static List<string> ParseCsvLine(string line)
    {
        var result = new List<string>();
        var sb = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"') { inQuotes = !inQuotes; continue; }
            if (c == ',' && !inQuotes) { result.Add(sb.ToString()); sb.Clear(); continue; }
            sb.Append(c);
        }
        result.Add(sb.ToString());
        return result;
    }
}
