using Dapper;
using Microsoft.Data.SqlClient;

namespace SendDoc.Api.Services.HapvidaBoletos;

public interface IHapvidaRemessaAprovacaoService
{
    Task<object> ListarAsync(string? q, string? tipo, string? status, DateTime? vencimentoDe, DateTime? vencimentoAte, DateTime? downloadDe, DateTime? downloadAte, int page, int pageSize, CancellationToken ct);
    Task<object?> ObterAsync(string nuRemessa, CancellationToken ct);
    Task<object> EnviarPdfAsync(string nuRemessa, string tpEnvio, int tpEspecie, string operador, IFormFile file, CancellationToken ct);
    Task<object> EnviarPdfsBulkAsync(string operador, IReadOnlyList<IFormFile> files, CancellationToken ct);
    Task<object> SincronizarStatusAsync(string nuRemessa, CancellationToken ct);
    Task<object> SincronizarStatusBulkAsync(IReadOnlyList<string>? nuRemessas, CancellationToken ct);
    Task<object> SincronizarPendentesConferenciaAsync(int maxPerRound, CancellationToken ct);
    Task<object> FinalizarAsync(string nuRemessa, string operador, CancellationToken ct);
}

public sealed class HapvidaRemessaAprovacaoService : IHapvidaRemessaAprovacaoService
{
    private readonly IConfiguration _cfg;
    private readonly IHapvidaGraficaClient _grafica;
    private readonly HapvidaGraficaOptions _graficaOpt;

    public HapvidaRemessaAprovacaoService(IConfiguration cfg, IHapvidaGraficaClient grafica, Microsoft.Extensions.Options.IOptions<HapvidaGraficaOptions> graficaOpt)
    {
        _cfg = cfg;
        _grafica = grafica;
        _graficaOpt = graficaOpt.Value;
    }

    public async Task<object> ListarAsync(string? q, string? tipo, string? status, DateTime? vencimentoDe, DateTime? vencimentoAte, DateTime? downloadDe, DateTime? downloadAte, int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var offset = (page - 1) * pageSize;
        var term = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        var tipoNorm = NormalizeTipo(tipo);
        var statusNorm = string.IsNullOrWhiteSpace(status) ? null : status.Trim();
        var vencDe = vencimentoDe?.Date;
        var vencAte = vencimentoAte?.Date;
        var downDe = downloadDe?.Date;
        var downAte = downloadAte?.Date;

        await using var cn = Open();
        const string where = @"
WHERE (@q IS NULL OR r.NuRemessa LIKE '%' + @q + '%'
       OR EXISTS (SELECT 1 FROM dbo.Hapvida_Remessa_Arquivo a
                  WHERE a.RemessaId = r.Id AND a.NomeArquivo LIKE '%' + @q + '%'))
  AND (@tipo IS NULL OR r.TipoLote = @tipo)
  AND (@status IS NULL OR r.StatusPortal = @status)
  AND (@vencDe IS NULL OR r.DtVencimento >= @vencDe)
  AND (@vencAte IS NULL OR r.DtVencimento <= @vencAte)
  AND (@downDe IS NULL OR CAST(r.DtDownload AS DATE) >= @downDe)
  AND (@downAte IS NULL OR CAST(r.DtDownload AS DATE) <= @downAte)";

        var total = await cn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.Hapvida_Remessa_Aprovacao r " + where,
            new { q = term, tipo = tipoNorm, status = statusNorm, vencDe, vencAte, downDe, downAte });

        var items = (await cn.QueryAsync<HapvidaRemessaListRow>(@"
SELECT r.Id, r.NuRemessa, r.TipoLote, r.StatusPortal, r.DtDownload, r.DtStatusHapvida, r.DtFinalizacao, r.MensagemStatus,
       r.DtVencimento, r.QtdRegistros,
       (SELECT COUNT(*) FROM dbo.Hapvida_Remessa_Arquivo a WHERE a.RemessaId = r.Id) AS QtdArquivos,
       (SELECT COUNT(*) FROM dbo.Hapvida_Remessa_Pdf p WHERE p.RemessaId = r.Id) AS QtdPdfs,
       (SELECT COUNT(*) FROM dbo.Hapvida_Remessa_Arquivo a WHERE a.RemessaId = r.Id AND a.EhCop = 1) AS QtdCop
  FROM dbo.Hapvida_Remessa_Aprovacao r
" + where + @"
 ORDER BY r.DtDownload DESC
 OFFSET @offset ROWS FETCH NEXT @pageSize ROWS ONLY",
            new { q = term, tipo = tipoNorm, status = statusNorm, vencDe, vencAte, downDe, downAte, offset, pageSize })).ToList();

        if (items.Count > 0)
        {
            var ids = items.Select(i => i.Id).ToList();
            var arquivos = (await cn.QueryAsync<HapvidaRemessaArquivoRow>(@"
SELECT a.RemessaId, a.Id, a.NumArquivo, a.NomeArquivo, a.CaminhoArquivo, a.EhCop, a.TpEspecie, a.DtDownload,
       a.DtVencimento, a.QtdRegistros, a.QtdEnvioS, a.QtdEnvioN
  FROM dbo.Hapvida_Remessa_Arquivo a
 WHERE a.RemessaId IN @ids
 ORDER BY a.EhCop, a.DtDownload, a.Id",
                new { ids })).ToList();
            var byRemessa = arquivos.GroupBy(a => a.RemessaId).ToDictionary(g => g.Key, g => g.ToList());
            var enrichedIds = new List<long>();
            foreach (var item in items)
            {
                item.Arquivos = byRemessa.TryGetValue(item.Id, out var list) ? list : [];
                if (item.DtVencimento is null || item.QtdRegistros is null or 0
                    || item.Arquivos.Any(a => a.QtdRegistros is null or 0 || (a.QtdEnvioS is null && a.QtdEnvioN is null)))
                {
                    await HapvidaArquivoTxtMetadata.EnriquecerRemessaAsync(cn, item.Id, ct);
                    enrichedIds.Add(item.Id);
                }
            }

            if (enrichedIds.Count > 0)
            {
                var refreshed = (await cn.QueryAsync<HapvidaRemessaListRow>(@"
SELECT Id, NuRemessa, TipoLote, StatusPortal, DtDownload, DtStatusHapvida, DtFinalizacao, MensagemStatus,
       DtVencimento, QtdRegistros,
       (SELECT COUNT(*) FROM dbo.Hapvida_Remessa_Arquivo a WHERE a.RemessaId = r.Id) AS QtdArquivos,
       (SELECT COUNT(*) FROM dbo.Hapvida_Remessa_Pdf p WHERE p.RemessaId = r.Id) AS QtdPdfs,
       (SELECT COUNT(*) FROM dbo.Hapvida_Remessa_Arquivo a WHERE a.RemessaId = r.Id AND a.EhCop = 1) AS QtdCop
  FROM dbo.Hapvida_Remessa_Aprovacao r
 WHERE r.Id IN @ids",
                    new { ids = enrichedIds })).ToDictionary(r => r.Id);

                var arquivosAtualizados = (await cn.QueryAsync<HapvidaRemessaArquivoRow>(@"
SELECT a.RemessaId, a.Id, a.NumArquivo, a.NomeArquivo, a.CaminhoArquivo, a.EhCop, a.TpEspecie, a.DtDownload,
       a.DtVencimento, a.QtdRegistros, a.QtdEnvioS, a.QtdEnvioN
  FROM dbo.Hapvida_Remessa_Arquivo a
 WHERE a.RemessaId IN @ids
 ORDER BY a.EhCop, a.DtDownload, a.Id",
                    new { ids = enrichedIds })).ToList();
                var arquivosByRemessa = arquivosAtualizados.GroupBy(a => a.RemessaId).ToDictionary(g => g.Key, g => g.ToList());

                foreach (var item in items)
                {
                    if (!enrichedIds.Contains(item.Id)) continue;
                    if (refreshed.TryGetValue(item.Id, out var row))
                    {
                        item.DtVencimento = row.DtVencimento;
                        item.QtdRegistros = row.QtdRegistros;
                    }
                    if (arquivosByRemessa.TryGetValue(item.Id, out var arqList))
                        item.Arquivos = arqList;
                }
            }

            var pdfRows = (await cn.QueryAsync<HapvidaRemessaPdfRow>(@"
SELECT p.RemessaId, p.Id, p.TpEnvio, p.TpEspecie, p.NomeArquivoPdf, p.FlStatus, p.DsMotivoRejeicao,
       p.CdRetornoPdf, p.NmOperador, p.DtUpload, p.DtValidacao, p.DtFinalizacao
  FROM dbo.Hapvida_Remessa_Pdf p
 WHERE p.RemessaId IN @ids
 ORDER BY p.TpEspecie, p.TpEnvio",
                new { ids })).ToList();
            var pdfsByRemessa = pdfRows.GroupBy(p => p.RemessaId).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var item in items)
            {
                PreencherTemEmailArquivos(item.Arquivos);
                item.Pdfs = pdfsByRemessa.TryGetValue(item.Id, out var pdfList) ? pdfList : [];
                item.TestesEsperados = HapvidaRemessaTestes.ModalidadesEsperadas(item.Arquivos, item.TipoLote).ToList();
            }
        }

        return new { total, page, pageSize, items };
    }

    public async Task<object?> ObterAsync(string nuRemessa, CancellationToken ct)
    {
        await using var cn = Open();
        var remessa = await cn.QueryFirstOrDefaultAsync<HapvidaRemessaListRow>(
            @"SELECT Id, NuRemessa, TipoLote, StatusPortal, DtDownload, DtStatusHapvida, DtFinalizacao, MensagemStatus,
                     DtVencimento, QtdRegistros
                FROM dbo.Hapvida_Remessa_Aprovacao WHERE NuRemessa = @nu",
            new { nu = nuRemessa });
        if (remessa is null) return null;

        var arquivos = (await cn.QueryAsync<HapvidaRemessaArquivoRow>(
            @"SELECT Id, NumArquivo, NomeArquivo, CaminhoArquivo, EhCop, TpEspecie, DtDownload,
                     DtVencimento, QtdRegistros, QtdEnvioS, QtdEnvioN
                FROM dbo.Hapvida_Remessa_Arquivo WHERE RemessaId = @id ORDER BY EhCop, DtDownload, Id",
            new { id = remessa.Id })).ToList();

        if (remessa.DtVencimento is null || remessa.QtdRegistros is null or 0
            || arquivos.Any(a => a.QtdRegistros is null or 0 || (a.QtdEnvioS is null && a.QtdEnvioN is null)))
        {
            await HapvidaArquivoTxtMetadata.EnriquecerRemessaAsync(cn, remessa.Id, ct);
            remessa = await cn.QueryFirstAsync<HapvidaRemessaListRow>(
                @"SELECT Id, NuRemessa, TipoLote, StatusPortal, DtDownload, DtStatusHapvida, DtFinalizacao, MensagemStatus,
                         DtVencimento, QtdRegistros
                    FROM dbo.Hapvida_Remessa_Aprovacao WHERE NuRemessa = @nu",
                new { nu = nuRemessa });
            arquivos = (await cn.QueryAsync<HapvidaRemessaArquivoRow>(
                @"SELECT Id, NumArquivo, NomeArquivo, CaminhoArquivo, EhCop, TpEspecie, DtDownload,
                         DtVencimento, QtdRegistros, QtdEnvioS, QtdEnvioN
                    FROM dbo.Hapvida_Remessa_Arquivo WHERE RemessaId = @id ORDER BY EhCop, DtDownload, Id",
                new { id = remessa.Id })).ToList();
        }

        PreencherTemEmailArquivos(arquivos);
        remessa.TestesEsperados = HapvidaRemessaTestes.ModalidadesEsperadas(arquivos, remessa.TipoLote).ToList();
        var pdfs = (await cn.QueryAsync<HapvidaRemessaPdfRow>(
            @"SELECT Id, TpEnvio, TpEspecie, NomeArquivoPdf, FlStatus, DsMotivoRejeicao, CdRetornoPdf, NmOperador, DtUpload, DtValidacao, DtFinalizacao
                FROM dbo.Hapvida_Remessa_Pdf WHERE RemessaId = @id ORDER BY TpEspecie, TpEnvio",
            new { id = remessa.Id })).ToList();

        return new { remessa, arquivos, pdfs, testesEsperados = remessa.TestesEsperados, graficaConfigurada = _grafica.IsConfigured, maxPdfUploadBytes = _graficaOpt.MaxPdfUploadBytes };
    }

    public async Task<object> EnviarPdfAsync(string nuRemessa, string tpEnvio, int tpEspecie, string operador, IFormFile file, CancellationToken ct)
    {
        tpEnvio = (tpEnvio ?? "").Trim().ToUpperInvariant();
        if (tpEnvio is not ("E" or "I"))
            throw new InvalidOperationException("tpEnvio deve ser E (Email) ou I (Impresso).");
        if (tpEspecie is not (53 or 54))
            throw new InvalidOperationException("tpEspecie deve ser 53 (Mensalidade) ou 54 (Coparticipacao).");
        if (file.Length <= 0)
            throw new InvalidOperationException("Arquivo PDF vazio.");
        ValidarTamanhoPdf(file.Length, file.FileName);

        await using var cn = Open();
        var remessa = await cn.QueryFirstOrDefaultAsync<HapvidaRemessaKeyRow>(
            "SELECT Id, TipoLote, StatusPortal FROM dbo.Hapvida_Remessa_Aprovacao WHERE NuRemessa = @nu",
            new { nu = nuRemessa });
        if (remessa is null)
            throw new KeyNotFoundException("Remessa nao encontrada.");
        if (!EhLoteGrafica(remessa.TipoLote))
            throw new InvalidOperationException("Somente remessa PF ou BE envia PDF para a API da grafica.");

        var arquivosEnvio = await CarregarArquivosComCanalAsync(cn, remessa.Id);
        if (!HapvidaRemessaTestes.Exige(arquivosEnvio, tpEnvio, tpEspecie, remessa.TipoLote))
        {
            var modalidade = tpEnvio == "E" ? "e-mail" : "impresso";
            var especie = tpEspecie == 54 ? "COP" : "mensalidade";
            var motivoBe = HapvidaRemessaTestes.EhBe(remessa.TipoLote)
                ? "Remessa BE e so carta: testes de e-mail nao se aplicam (somente Imp / COP Imp)."
                : "O canal S/N da linha 11 define se ha carta e/ou e-mail.";
            throw new InvalidOperationException(
                $"Esta remessa nao exige teste de {modalidade} ({especie}). " + motivoBe);
        }

        var flAtual = await cn.QueryFirstOrDefaultAsync<string>(
            @"SELECT FlStatus FROM dbo.Hapvida_Remessa_Pdf
               WHERE RemessaId = @id AND TpEnvio = @tp AND TpEspecie = @esp",
            new { id = remessa.Id, tp = tpEnvio, esp = tpEspecie });
        if (!string.IsNullOrEmpty(flAtual) && flAtual is "P" or "V" or "F")
            throw new InvalidOperationException("Ja existe PDF nesta modalidade com status " + flAtual + ". Reenvio so apos rejeicao (R).");

        await using var stream = file.OpenReadStream();
        var upload = await _grafica.UploadAsync(nuRemessa, tpEnvio, tpEspecie, operador, stream, file.FileName, ct);
        if (!upload.Sucesso)
            throw new InvalidOperationException(FormatUploadError(upload, nuRemessa, tpEnvio, tpEspecie));

        var fl = upload.Sucesso ? "P" : (flAtual ?? "P");
        await cn.ExecuteAsync(@"
MERGE dbo.Hapvida_Remessa_Pdf AS tgt
USING (SELECT @RemessaId AS RemessaId, @TpEnvio AS TpEnvio, @TpEspecie AS TpEspecie) AS src
   ON tgt.RemessaId = src.RemessaId AND tgt.TpEnvio = src.TpEnvio AND tgt.TpEspecie = src.TpEspecie
WHEN MATCHED THEN
    UPDATE SET NomeArquivoPdf = @Nome, FlStatus = @Fl, DsMotivoRejeicao = NULL,
               CdRetornoPdf = @Cd, NmOperador = @Op, DtUpload = SYSUTCDATETIME(), DtValidacao = NULL
WHEN NOT MATCHED THEN
    INSERT (RemessaId, TpEnvio, TpEspecie, NomeArquivoPdf, FlStatus, CdRetornoPdf, NmOperador, DtUpload)
    VALUES (@RemessaId, @TpEnvio, @TpEspecie, @Nome, @Fl, @Cd, @Op, SYSUTCDATETIME());
", new
        {
            RemessaId = remessa.Id,
            TpEnvio = tpEnvio,
            TpEspecie = tpEspecie,
            Nome = file.FileName,
            Fl = fl,
            Cd = (object?)upload.CdRetornoPdf ?? DBNull.Value,
            Op = operador
        });

        await RecalcularStatusPortalAsync(cn, remessa.Id);
        return new
        {
            sucesso = upload.Sucesso,
            mensagem = upload.Mensagem,
            cdRetornoPdf = upload.CdRetornoPdf,
            flStatus = fl
        };
    }

    public async Task<object> EnviarPdfsBulkAsync(string operador, IReadOnlyList<IFormFile> files, CancellationToken ct)
    {
        if (files.Count == 0)
            throw new InvalidOperationException("Nenhum arquivo enviado.");

        var results = new List<object>();
        var okCount = 0;
        foreach (var file in files)
        {
            var fileName = file.FileName ?? "";
            if (!HapvidaPdfTestFileParser.TryParse(fileName, out var parsed, out var parseError))
            {
                results.Add(new { arquivo = fileName, sucesso = false, mensagem = parseError });
                continue;
            }

            try
            {
                await using var cn = Open();
                var remessa = await cn.QueryFirstOrDefaultAsync<HapvidaRemessaBulkRow>(@"
SELECT r.Id, r.NuRemessa, r.TipoLote,
       (SELECT COUNT(*) FROM dbo.Hapvida_Remessa_Arquivo a WHERE a.RemessaId = r.Id) AS QtdArquivos,
       (SELECT COUNT(*) FROM dbo.Hapvida_Remessa_Arquivo a WHERE a.RemessaId = r.Id AND a.EhCop = 1) AS QtdCop
  FROM dbo.Hapvida_Remessa_Aprovacao r
 WHERE r.NuRemessa = @nu",
                    new { nu = parsed!.NuRemessa });
                if (remessa is null)
                {
                    results.Add(new { arquivo = fileName, nuRemessa = parsed.NuRemessa, sucesso = false, mensagem = "Remessa nao encontrada." });
                    continue;
                }
                if (!EhLoteGrafica(remessa.TipoLote))
                {
                    results.Add(new { arquivo = fileName, nuRemessa = parsed.NuRemessa, sucesso = false, mensagem = "Somente remessa PF ou BE envia PDF." });
                    continue;
                }
                var perfil = HapvidaRemessaPerfil.FromContagens(remessa.QtdArquivos, remessa.QtdCop);
                if (parsed.TpEspecie == 54 && perfil == HapvidaRemessaPerfil.Normal)
                {
                    results.Add(new { arquivo = fileName, nuRemessa = parsed.NuRemessa, sucesso = false, mensagem = "Remessa sem arquivo COP — PDF de coparticipacao ignorado." });
                    continue;
                }
                if (parsed.TpEspecie == 53 && perfil == HapvidaRemessaPerfil.Cop)
                {
                    results.Add(new { arquivo = fileName, nuRemessa = parsed.NuRemessa, sucesso = false, mensagem = "Remessa so COP — PDF de mensalidade ignorado." });
                    continue;
                }

                var data = await EnviarPdfAsync(parsed.NuRemessa, parsed.TpEnvio, parsed.TpEspecie, operador, file, ct);
                okCount++;
                results.Add(new
                {
                    arquivo = fileName,
                    nuRemessa = parsed.NuRemessa,
                    tpEnvio = parsed.TpEnvio,
                    tpEspecie = parsed.TpEspecie,
                    sucesso = true,
                    resultado = data
                });
            }
            catch (Exception ex)
            {
                results.Add(new
                {
                    arquivo = fileName,
                    nuRemessa = parsed!.NuRemessa,
                    tpEnvio = parsed.TpEnvio,
                    tpEspecie = parsed.TpEspecie,
                    sucesso = false,
                    mensagem = ex.Message
                });
            }
        }

        return new { total = results.Count, sucesso = okCount, falhas = results.Count - okCount, items = results };
    }

    public async Task<object> SincronizarStatusAsync(string nuRemessa, CancellationToken ct)
    {
        await using var cn = Open();
        var remessa = await cn.QueryFirstOrDefaultAsync<HapvidaRemessaKeyRow>(
            "SELECT Id, TipoLote, StatusPortal FROM dbo.Hapvida_Remessa_Aprovacao WHERE NuRemessa = @nu",
            new { nu = nuRemessa });
        if (remessa is null)
            throw new KeyNotFoundException("Remessa nao encontrada.");
        if (!EhLoteGrafica(remessa.TipoLote))
            throw new InvalidOperationException("Consulta da grafica vale somente para remessa PF ou BE.");
        if (StatusPortalEncerrado(remessa.StatusPortal))
        {
            var pdfsEnc = await cn.QueryAsync<HapvidaRemessaPdfRow>(
                @"SELECT RemessaId, Id, TpEnvio, TpEspecie, NomeArquivoPdf, FlStatus, DsMotivoRejeicao,
                         CdRetornoPdf, NmOperador, DtUpload, DtValidacao, DtFinalizacao
                    FROM dbo.Hapvida_Remessa_Pdf WHERE RemessaId = @id ORDER BY TpEspecie, TpEnvio",
                new { id = remessa.Id });
            return new
            {
                nuRemessa,
                statusPortal = remessa.StatusPortal,
                pdfs = pdfsEnc,
                mensagem = "Remessa ja aprovada ou finalizada — consulta Hapvida nao necessaria."
            };
        }

        var status = await _grafica.GetStatusAsync(nuRemessa, ct);
        var arquivosSync = await CarregarArquivosComCanalAsync(cn, remessa.Id);
        await AplicarStatusHapvidaAsync(cn, remessa.Id, remessa.TipoLote, status.Pdfs, arquivosSync);

        var portal = await RecalcularStatusPortalAsync(cn, remessa.Id);
        return new { nuRemessa, statusPortal = portal, pdfs = status.Pdfs };
    }

    public async Task<object> SincronizarStatusBulkAsync(IReadOnlyList<string>? nuRemessas, CancellationToken ct)
    {
        await using var cn = Open();
        List<string> lista;
        if (nuRemessas is { Count: > 0 })
        {
            lista = nuRemessas.Select(n => (n ?? "").Trim()).Where(n => n.Length > 0).Distinct().ToList();
        }
        else
        {
            lista = (await cn.QueryAsync<string>(@"
SELECT NuRemessa FROM dbo.Hapvida_Remessa_Aprovacao WITH (NOLOCK)
 WHERE TipoLote IN ('PF', 'BE')
   AND StatusPortal IN ('AguardandoTeste', 'EmConferencia', 'Rejeitado')
 ORDER BY DtDownload DESC")).ToList();
        }

        var items = new List<object>();
        var ok = 0;
        foreach (var nu in lista)
        {
            try
            {
                var st = await cn.ExecuteScalarAsync<string>(
                    "SELECT StatusPortal FROM dbo.Hapvida_Remessa_Aprovacao WHERE NuRemessa = @nu",
                    new { nu });
                if (StatusPortalEncerrado(st))
                {
                    items.Add(new { nuRemessa = nu, sucesso = true, ignorado = true, mensagem = "Ja aprovada/finalizada." });
                    ok++;
                    continue;
                }
                var r = await SincronizarStatusAsync(nu, ct);
                ok++;
                items.Add(new { nuRemessa = nu, sucesso = true, resultado = r });
            }
            catch (Exception ex)
            {
                items.Add(new { nuRemessa = nu, sucesso = false, mensagem = ex.Message });
            }
        }

        return new { total = items.Count, sucesso = ok, falhas = items.Count - ok, items };
    }

    public async Task<object> SincronizarPendentesConferenciaAsync(int maxPerRound, CancellationToken ct)
    {
        var take = Math.Clamp(maxPerRound, 1, 200);
        await using var cn = Open();
        var lista = (await cn.QueryAsync<string>($@"
SELECT TOP ({take}) r.NuRemessa
  FROM dbo.Hapvida_Remessa_Aprovacao r WITH (NOLOCK)
 WHERE r.TipoLote IN ('PF', 'BE')
   AND r.StatusPortal NOT IN ('Aprovado', 'Finalizado', 'Automatico')
   AND EXISTS (
         SELECT 1
           FROM dbo.Hapvida_Remessa_Pdf p WITH (NOLOCK)
          WHERE p.RemessaId = r.Id
            AND p.FlStatus = 'P'
       )
 ORDER BY r.DtDownload ASC")).ToList();

        if (lista.Count == 0)
            return new { total = 0, sucesso = 0, falhas = 0, items = Array.Empty<object>() };

        return await SincronizarStatusBulkAsync(lista, ct);
    }

    public async Task<object> FinalizarAsync(string nuRemessa, string operador, CancellationToken ct)
    {
        await using var cn = Open();
        var remessa = await cn.QueryFirstOrDefaultAsync<HapvidaRemessaKeyRow>(
            "SELECT Id, TipoLote FROM dbo.Hapvida_Remessa_Aprovacao WHERE NuRemessa = @nu",
            new { nu = nuRemessa });
        if (remessa is null)
            throw new KeyNotFoundException("Remessa nao encontrada.");
        if (!EhLoteGrafica(remessa.TipoLote))
            throw new InvalidOperationException("Finalizar vale somente para remessa PF ou BE.");

        var arquivosFin = await CarregarArquivosComCanalAsync(cn, remessa.Id);
        var expectedFin = HapvidaRemessaTestes.ModalidadesEsperadas(arquivosFin, remessa.TipoLote);
        var pdfRowsFin = (await cn.QueryAsync<(string TpEnvio, int TpEspecie, string FlStatus)>(
            "SELECT TpEnvio, TpEspecie, FlStatus FROM dbo.Hapvida_Remessa_Pdf WHERE RemessaId = @id",
            new { id = remessa.Id })).ToList();
        IReadOnlyList<string> pdfs;
        if (expectedFin.Count > 0)
        {
            var byKey = pdfRowsFin.ToDictionary(
                p => $"{p.TpEnvio}-{p.TpEspecie}",
                p => p.FlStatus,
                StringComparer.OrdinalIgnoreCase);
            pdfs = expectedFin.Select(k => byKey.TryGetValue(k, out var fl) ? fl : "").ToList();
        }
        else
        {
            pdfs = pdfRowsFin.Select(p => p.FlStatus).ToList();
        }
        if (pdfs.Count == 0 || pdfs.Any(string.IsNullOrEmpty))
            throw new InvalidOperationException("Nenhum PDF enviado para as modalidades exigidas desta remessa.");
        if (pdfs.Any(p => p != "V"))
            throw new InvalidOperationException("Todos os PDFs exigidos precisam estar validados (V) para finalizar.");

        var result = await _grafica.FinalizarAsync(nuRemessa, ct);
        if (!result.Sucesso)
            throw new InvalidOperationException(result.Mensagem ?? "Falha ao finalizar na Hapvida.");

        await cn.ExecuteAsync(@"
UPDATE dbo.Hapvida_Remessa_Pdf
   SET FlStatus = 'F', DtFinalizacao = SYSUTCDATETIME()
 WHERE RemessaId = @id;
UPDATE dbo.Hapvida_Remessa_Aprovacao
   SET StatusPortal = 'Finalizado', DtFinalizacao = SYSUTCDATETIME(), MensagemStatus = @msg
 WHERE Id = @id;
", new { id = remessa.Id, msg = result.Mensagem });

        return new { sucesso = result.Sucesso, mensagem = result.Mensagem, operador };
    }

    private async Task<string> RecalcularStatusPortalAsync(SqlConnection cn, long remessaId)
    {
        var tipo = await cn.ExecuteScalarAsync<string>(
            "SELECT TipoLote FROM dbo.Hapvida_Remessa_Aprovacao WHERE Id = @id",
            new { id = remessaId });
        if (string.Equals(tipo, "PJ", StringComparison.OrdinalIgnoreCase)
            || string.Equals(tipo, "MISTO", StringComparison.OrdinalIgnoreCase))
            return tipo == "PJ" ? "Automatico" : (tipo ?? "AguardandoTeste");

        var arquivos = await CarregarArquivosComCanalAsync(cn, remessaId);
        var expected = HapvidaRemessaTestes.ModalidadesEsperadas(arquivos, tipo);
        var pdfRows = (await cn.QueryAsync<(string TpEnvio, int TpEspecie, string FlStatus)>(
            "SELECT TpEnvio, TpEspecie, FlStatus FROM dbo.Hapvida_Remessa_Pdf WHERE RemessaId = @id",
            new { id = remessaId })).ToList();

        List<string?> flags;
        if (expected.Count > 0)
        {
            var byKey = pdfRows.ToDictionary(
                p => $"{p.TpEnvio}-{p.TpEspecie}",
                p => p.FlStatus,
                StringComparer.OrdinalIgnoreCase);
            flags = expected.Select(k => byKey.TryGetValue(k, out var fl) ? fl : null).ToList();
        }
        else
        {
            flags = pdfRows.Select(p => (string?)p.FlStatus).ToList();
        }

        string portal;
        if (flags.Count == 0 || flags.All(f => f is null)) portal = "AguardandoTeste";
        else if (flags.Any(f => f == "R")) portal = "Rejeitado";
        else if (flags.Any(f => f is null)) portal = "EmConferencia";
        else if (flags.All(f => f == "F")) portal = "Finalizado";
        else if (flags.All(f => f is "V" or "F") && flags.Any(f => f == "V")) portal = "Aprovado";
        else portal = "EmConferencia";

        await cn.ExecuteAsync(@"
UPDATE dbo.Hapvida_Remessa_Aprovacao
   SET StatusPortal = @st, DtStatusHapvida = SYSUTCDATETIME()
 WHERE Id = @id AND TipoLote IN ('PF', 'BE')",
            new { id = remessaId, st = portal });
        return portal;
    }

    private static void PreencherTemEmailArquivos(IEnumerable<HapvidaRemessaArquivoRow> arquivos)
    {
        foreach (var arq in arquivos)
        {
            if (arq.QtdEnvioS.HasValue || arq.QtdEnvioN.HasValue)
            {
                arq.TemEnvioS = (arq.QtdEnvioS ?? 0) > 0;
                arq.TemEnvioN = (arq.QtdEnvioN ?? 0) > 0;
            }

            if (arq.TemEmailLinha11.HasValue && arq.TemEnvioS.HasValue)
                continue;

            var meta = HapvidaArquivoTxtMetadata.ReadFromFile(arq.CaminhoArquivo);
            arq.TemEmailLinha11 ??= meta.TemEmailLinha11;
            arq.TemEnvioS ??= meta.TemEnvioS;
            arq.TemEnvioN ??= meta.TemEnvioN;
            if (!arq.QtdEnvioS.HasValue && meta.TemEnvioS.HasValue) arq.QtdEnvioS = meta.QtdEnvioS;
            if (!arq.QtdEnvioN.HasValue && meta.TemEnvioN.HasValue) arq.QtdEnvioN = meta.QtdEnvioN;
        }
    }

    private async Task<List<HapvidaRemessaArquivoRow>> CarregarArquivosComCanalAsync(SqlConnection cn, long remessaId)
    {
        var arquivos = (await cn.QueryAsync<HapvidaRemessaArquivoRow>(@"
SELECT RemessaId, Id, NumArquivo, NomeArquivo, CaminhoArquivo, EhCop, TpEspecie, DtDownload,
       DtVencimento, QtdRegistros, QtdEnvioS, QtdEnvioN
  FROM dbo.Hapvida_Remessa_Arquivo
 WHERE RemessaId = @id
 ORDER BY EhCop, DtDownload, Id",
            new { id = remessaId })).ToList();
        PreencherTemEmailArquivos(arquivos);
        return arquivos;
    }

    private static async Task AplicarStatusHapvidaAsync(
        SqlConnection cn,
        long remessaId,
        string? tipoLote,
        IEnumerable<HapvidaGraficaPdfStatus> pdfs,
        IReadOnlyCollection<HapvidaRemessaArquivoRow> arquivos)
    {
        var expected = HapvidaRemessaTestes.ModalidadesEsperadas(arquivos, tipoLote);
        foreach (var pdf in pdfs)
        {
            var tp = (pdf.TpEnvio ?? "").Trim().ToUpperInvariant();
            if (tp is not ("E" or "I") || pdf.TpEspecie is not (53 or 54))
                continue;
            if (expected.Count > 0 && !expected.Contains($"{tp}-{pdf.TpEspecie}"))
                continue;
            var fl = (pdf.FlStatus ?? "P").Trim().ToUpperInvariant();
            if (fl is not ("P" or "V" or "R" or "F")) fl = "P";

            await cn.ExecuteAsync(@"
MERGE dbo.Hapvida_Remessa_Pdf AS tgt
USING (SELECT @RemessaId AS RemessaId, @TpEnvio AS TpEnvio, @TpEspecie AS TpEspecie) AS src
   ON tgt.RemessaId = src.RemessaId AND tgt.TpEnvio = src.TpEnvio AND tgt.TpEspecie = src.TpEspecie
WHEN MATCHED THEN
    UPDATE SET FlStatus = @Fl,
               DsMotivoRejeicao = @Motivo,
               CdRetornoPdf = COALESCE(@Cd, tgt.CdRetornoPdf),
               NomeArquivoPdf = COALESCE(@Nome, tgt.NomeArquivoPdf),
               DtValidacao = CASE WHEN @Fl IN ('V','R','F') THEN SYSUTCDATETIME() ELSE tgt.DtValidacao END,
               DtFinalizacao = CASE WHEN @Fl = 'F' THEN SYSUTCDATETIME() ELSE tgt.DtFinalizacao END
WHEN NOT MATCHED THEN
    INSERT (RemessaId, TpEnvio, TpEspecie, NomeArquivoPdf, FlStatus, DsMotivoRejeicao, CdRetornoPdf, DtValidacao)
    VALUES (@RemessaId, @TpEnvio, @TpEspecie, @Nome, @Fl, @Motivo, @Cd, SYSUTCDATETIME());
", new
            {
                RemessaId = remessaId,
                TpEnvio = tp,
                TpEspecie = pdf.TpEspecie,
                Fl = fl,
                Motivo = (object?)pdf.DsMotivoRejeicao ?? DBNull.Value,
                Cd = (object?)pdf.CdRetornoPdf ?? DBNull.Value,
                Nome = (object?)pdf.NmArquivoPdf ?? DBNull.Value
            });
        }
    }

    private static bool StatusPortalEncerrado(string? statusPortal)
    {
        var st = (statusPortal ?? "").Trim();
        return st is "Aprovado" or "Finalizado" or "Automatico";
    }

    private SqlConnection Open()
    {
        var cs = _cfg.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("DefaultConnection ausente.");
        return new SqlConnection(cs);
    }

    private static string? NormalizeTipo(string? tipo)
    {
        if (string.IsNullOrWhiteSpace(tipo)) return null;
        var t = tipo.Trim().ToUpperInvariant();
        return t is "PF" or "PJ" or "MISTO" or "BE" ? t : null;
    }

    private static bool EhLoteGrafica(string? tipo)
    {
        var t = (tipo ?? "").Trim().ToUpperInvariant();
        return t is "PF" or "BE";
    }

    private void ValidarTamanhoPdf(long length, string? fileName)
    {
        var max = _graficaOpt.MaxPdfUploadBytes > 0 ? _graficaOpt.MaxPdfUploadBytes : 5_242_880;
        if (length <= max) return;
        var mb = (length / 1024.0 / 1024.0).ToString("0.##");
        var maxMb = (max / 1024.0 / 1024.0).ToString("0.##");
        throw new InvalidOperationException(
            $"PDF {(string.IsNullOrWhiteSpace(fileName) ? "" : Path.GetFileName(fileName) + " ")}{mb} MB excede o limite da Hapvida ({maxMb} MB). " +
            "Use amostra enxuta (1 pagina) ou comprima o PDF antes do envio.");
    }

    private static string FormatUploadError(HapvidaGraficaUploadResult upload, string nuRemessa, string tpEnvio, int tpEspecie)
    {
        var modalidade = tpEnvio == "E" ? "Email" : "Impresso";
        var especie = tpEspecie == 54 ? "Coparticipacao (54)" : "Mensalidade (53)";
        var msg = upload.Mensagem ?? "Falha no upload Hapvida.";
        if (msg.Contains("Maximum upload size", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("FileTooLarge", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("UT000054", StringComparison.OrdinalIgnoreCase))
        {
            msg = "A API Hapvida rejeitou o PDF por tamanho (limite dela). Comprima o arquivo ou confirme o limite com a Hapvida.";
        }
        var detail = $"Remessa {nuRemessa} · {modalidade} · {especie}: {msg}";
        if (upload.HttpStatus >= 400 && !string.IsNullOrWhiteSpace(upload.Raw))
        {
            var raw = upload.Raw.Trim();
            if (raw.Length > 300) raw = raw[..300] + "...";
            detail += " | " + raw;
        }
        return detail;
    }
}

internal sealed class HapvidaRemessaListRow
{
    public long Id { get; set; }
    public string NuRemessa { get; set; } = "";
    public string TipoLote { get; set; } = "";
    public string StatusPortal { get; set; } = "";
    public DateTime DtDownload { get; set; }
    public DateTime? DtStatusHapvida { get; set; }
    public DateTime? DtFinalizacao { get; set; }
    public string? MensagemStatus { get; set; }
    public DateTime? DtVencimento { get; set; }
    public int? QtdRegistros { get; set; }
    public int QtdArquivos { get; set; }
    public int QtdPdfs { get; set; }
    public int QtdCop { get; set; }
    public List<HapvidaRemessaArquivoRow> Arquivos { get; set; } = [];
    public List<HapvidaRemessaPdfRow> Pdfs { get; set; } = [];
    public List<string> TestesEsperados { get; set; } = [];
}

internal sealed class HapvidaRemessaBulkRow
{
    public long Id { get; set; }
    public string NuRemessa { get; set; } = "";
    public string TipoLote { get; set; } = "";
    public int QtdArquivos { get; set; }
    public int QtdCop { get; set; }
}

internal static class HapvidaRemessaPerfil
{
    public const string Normal = "normal";
    public const string Misto = "misto";
    public const string Cop = "cop";

    public static string FromContagens(int qtdArquivos, int qtdCop)
    {
        if (qtdCop > 0 && qtdArquivos == qtdCop) return Cop;
        if (qtdCop > 0) return Misto;
        return Normal;
    }
}

internal sealed class HapvidaRemessaKeyRow
{
    public long Id { get; set; }
    public string TipoLote { get; set; } = "";
    public string? StatusPortal { get; set; }
}

internal sealed class HapvidaRemessaArquivoRow
{
    public long RemessaId { get; set; }
    public long Id { get; set; }
    public string? NumArquivo { get; set; }
    public string NomeArquivo { get; set; } = "";
    public string? CaminhoArquivo { get; set; }
    public bool EhCop { get; set; }
    public int TpEspecie { get; set; }
    public DateTime DtDownload { get; set; }
    public DateTime? DtVencimento { get; set; }
    public int? QtdRegistros { get; set; }
    public bool? TemEmailLinha11 { get; set; }
    public bool? TemEnvioS { get; set; }
    public bool? TemEnvioN { get; set; }
    public int? QtdEnvioS { get; set; }
    public int? QtdEnvioN { get; set; }
}

internal sealed class HapvidaRemessaPdfRow
{
    public long RemessaId { get; set; }
    public long Id { get; set; }
    public string TpEnvio { get; set; } = "";
    public int TpEspecie { get; set; }
    public string? NomeArquivoPdf { get; set; }
    public string FlStatus { get; set; } = "";
    public string? DsMotivoRejeicao { get; set; }
    public int? CdRetornoPdf { get; set; }
    public string? NmOperador { get; set; }
    public DateTime? DtUpload { get; set; }
    public DateTime? DtValidacao { get; set; }
    public DateTime? DtFinalizacao { get; set; }
}
