using Microsoft.Data.SqlClient;

namespace NotificacaoRemessaBackfill;

internal static class MigratePathsCommand
{
    private const string OldPrefix = @"F:\ENTRADA\ENVIOS_HAPVIDA\";
    private const string OldUnc = @"\\192.168.18.115\entrada2\ENVIOS_HAPVIDA\";
    private const string NewPrefix = @"E:\ENTRADA\ENVIOS_HAPVIDA\";

    private static readonly string[] DefaultNuRemessas =
    {
        "318582", "318581", "318580", "318579", "318578", "318577", "318576", "318575",
        "318571", "318570", "318569", "318568", "318567", "318566"
    };

    public static async Task<int> RunAsync(SqlConnection cn, bool dryRun, IReadOnlyList<string>? nuList = null)
    {
        nuList ??= DefaultNuRemessas;
        var paramNames = nuList.Select((_, i) => "@n" + i).ToList();
        var sqlIn = string.Join(",", paramNames);

        await using var sel = new SqlCommand($@"
SELECT r.Id, r.NuRemessa, r.NuArquivo, r.StatusPortal,
       r.CaminhoPipelineBase, r.CaminhoRecebido
  FROM dbo.Notificacao_Remessa_Aprovacao r WITH (NOLOCK)
 WHERE r.NuRemessa IN ({sqlIn})
   AND r.StatusPortal IN (N'AguardandoAprovacao', N'EmConferencia')
 ORDER BY r.NuRemessa DESC, r.NuArquivo", cn) { CommandTimeout = 60 };
        for (var i = 0; i < nuList.Count; i++)
            sel.Parameters.AddWithValue(paramNames[i], nuList[i]);

        var rows = new List<Row>();
        await using (var rd = await sel.ExecuteReaderAsync())
        {
            while (await rd.ReadAsync())
            {
                rows.Add(new Row(
                    rd.GetInt64(0),
                    rd.GetString(1),
                    rd.GetString(2),
                    rd.GetString(3),
                    rd.IsDBNull(4) ? null : rd.GetString(4),
                    rd.IsDBNull(5) ? null : rd.GetString(5)));
            }
        }

        Console.WriteLine($"Remessas (nao aprovadas): {rows.Count} | dryRun={dryRun}");
        var updated = 0;
        var skipped = 0;

        foreach (var row in rows)
        {
            var newPipe = MigratePath(row.Pipe) ?? row.Pipe;
            var newRec = MigratePath(row.Rec) ?? row.Rec;
            var pipeChanged = !string.Equals(row.Pipe, newPipe, StringComparison.OrdinalIgnoreCase);
            var recChanged = !string.Equals(row.Rec, newRec, StringComparison.OrdinalIgnoreCase);

            Console.WriteLine($"{row.NuR}/{row.NuA} [{row.St}]");
            if (pipeChanged) Console.WriteLine($"  Pipeline: {row.Pipe} -> {newPipe}");
            if (recChanged) Console.WriteLine($"  Recebido: {row.Rec} -> {newRec}");

            if (!pipeChanged && !recChanged)
            {
                skipped++;
                continue;
            }

            if (!dryRun)
            {
                await using var upd = new SqlCommand(@"
UPDATE dbo.Notificacao_Remessa_Aprovacao
   SET CaminhoPipelineBase = @pipe,
       CaminhoRecebido = @rec,
       MensagemStatus = COALESCE(NULLIF(MensagemStatus, N''), N'') +
           CASE WHEN MensagemStatus IS NULL OR MensagemStatus = N'' THEN N'' ELSE N' | ' END
           + N'Caminhos migrados F:115 -> E:101 Downloads.'
 WHERE Id = @Id", cn);
                upd.Parameters.AddWithValue("@Id", row.Id);
                upd.Parameters.AddWithValue("@pipe", (object?)newPipe ?? DBNull.Value);
                upd.Parameters.AddWithValue("@rec", (object?)newRec ?? DBNull.Value);
                await upd.ExecuteNonQueryAsync();
            }

            await using var selArq = new SqlCommand(
                "SELECT Id, CaminhoArquivo FROM dbo.Notificacao_Remessa_Arquivo WHERE RemessaId = @Id", cn);
            selArq.Parameters.AddWithValue("@Id", row.Id);
            await using var rda = await selArq.ExecuteReaderAsync();
            var arquivos = new List<(long Aid, string? Path)>();
            while (await rda.ReadAsync())
                arquivos.Add((rda.GetInt64(0), rda.IsDBNull(1) ? null : rda.GetString(1)));
            await rda.CloseAsync();

            foreach (var (aid, path) in arquivos)
            {
                var np = MigratePath(path);
                if (np is null || string.Equals(path, np, StringComparison.OrdinalIgnoreCase)) continue;
                Console.WriteLine($"  Arquivo: {path} -> {np}");
                if (!dryRun)
                {
                    await using var u2 = new SqlCommand(
                        "UPDATE dbo.Notificacao_Remessa_Arquivo SET CaminhoArquivo = @p WHERE Id = @Id", cn);
                    u2.Parameters.AddWithValue("@Id", aid);
                    u2.Parameters.AddWithValue("@p", np);
                    await u2.ExecuteNonQueryAsync();
                }
            }

            updated++;
        }

        Console.WriteLine($"Concluido: atualizadas={updated} sem mudanca={skipped}");
        return 0;
    }

    private static string? MigratePath(string? p)
    {
        if (string.IsNullOrWhiteSpace(p)) return p;
        var s = p.Trim().Replace('/', '\\');
        string? tail = null;
        if (s.StartsWith(OldPrefix, StringComparison.OrdinalIgnoreCase))
            tail = s[OldPrefix.Length..];
        else if (s.StartsWith(OldUnc, StringComparison.OrdinalIgnoreCase))
            tail = s[OldUnc.Length..];

        if (tail is null) return null;
        tail = tail.Replace("DOWNLOADS\\", "Downloads\\", StringComparison.OrdinalIgnoreCase);
        return NewPrefix + tail;
    }

    private sealed record Row(long Id, string NuR, string NuA, string St, string? Pipe, string? Rec);
}
