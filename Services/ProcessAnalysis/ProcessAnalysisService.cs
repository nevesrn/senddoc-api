using System.Globalization;

using System.Text;



namespace SendDoc.Api.Services.ProcessAnalysis;



public interface IProcessAnalysisService

{

    IReadOnlyList<ProcessSystemInfo> GetSystems();

    ProcessAnalysisSearchResult Search(string? query, string? systemFilter, int limit = 20);

    ProcessAnalysisSearchResult SearchRecupera(string? query, int limit = 20);

    int GetRecuperaCount();

    ProcessCatalogEntry? GetById(string id);

    ProcessCatalogEntry? GetRecuperaById(string id);

    ProcessCatalogEntry? GetRecuperaByMenuName(string menuName);

    RecuperaAlterContextDto? BuildRecuperaAlterContext(string catalogIdOrMenuName);

    Task<RecuperaCatalogMetaDto?> GetRecuperaCatalogMetaAsync(CancellationToken ct);

    void InvalidateRecuperaCache();

}



public sealed class ProcessAnalysisService : IProcessAnalysisService

{

    private readonly object _lock = new();

    private IReadOnlyList<ProcessCatalogEntry>? _cache;

    private IReadOnlyList<ProcessCatalogEntry>? _recuperaCache;

    private readonly ProcessAnalysisOptions _options;

    private readonly IRecuperaProcessCatalogStore _catalogStore;



    public ProcessAnalysisService(IConfiguration configuration, IRecuperaProcessCatalogStore catalogStore)

    {

        _catalogStore = catalogStore;

        _options = new ProcessAnalysisOptions

        {

            ProgramasRoot = configuration["ProcessAnalysis:ProgramasRoot"]

                ?? @"C:\ENTRADA\PROGRAMAS",

            KnowledgeRoot = configuration["ProcessAnalysis:KnowledgeRoot"]

                ?? Path.Combine(configuration["ProcessAnalysis:ProgramasRoot"] ?? @"C:\ENTRADA\PROGRAMAS", "SendDoc-Knowledge")

        };

    }



    public void InvalidateRecuperaCache()

    {

        lock (_lock)

        {

            _recuperaCache = null;

        }

    }



    public Task<RecuperaCatalogMetaDto?> GetRecuperaCatalogMetaAsync(CancellationToken ct)

        => _catalogStore.GetMetaAsync(ct);



    public IReadOnlyList<ProcessSystemInfo> GetSystems()

    {

        var catalog = GetCatalog();

        return catalog

            .GroupBy(c => c.System, StringComparer.OrdinalIgnoreCase)

            .Select(g => new ProcessSystemInfo(g.Key, g.Count()))

            .OrderBy(s => s.System, StringComparer.OrdinalIgnoreCase)

            .ToList();

    }



    public ProcessAnalysisSearchResult SearchRecupera(string? query, int limit = 20)

        => SearchInternal(query, GetRecuperaCatalog(), limit);



    public int GetRecuperaCount() => GetRecuperaCatalog().Count;



    public ProcessCatalogEntry? GetRecuperaById(string id)

        => GetRecuperaCatalog().FirstOrDefault(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase));



    public ProcessCatalogEntry? GetRecuperaByMenuName(string menuName)

    {

        if (string.IsNullOrWhiteSpace(menuName))

            return null;



        var normalized = menuName.Trim();

        return GetRecuperaCatalog().FirstOrDefault(c =>

            c.Name.Equals(normalized, StringComparison.OrdinalIgnoreCase));

    }



    public RecuperaAlterContextDto? BuildRecuperaAlterContext(string catalogIdOrMenuName)

    {

        if (string.IsNullOrWhiteSpace(catalogIdOrMenuName))

            return null;



        if (_catalogStore is RecuperaProcessCatalogStore storeImpl)

        {

            var fromDb = storeImpl.GetAlterContextAsync(catalogIdOrMenuName, CancellationToken.None)

                .GetAwaiter().GetResult();

            if (fromDb is not null)

                return fromDb;

        }



        var entry = GetRecuperaById(catalogIdOrMenuName)

            ?? GetRecuperaByMenuName(catalogIdOrMenuName);

        if (entry is null)

            return null;



        return RecuperaAlterContextBuilder.Build(_options, entry);

    }



    public ProcessAnalysisSearchResult Search(string? query, string? systemFilter, int limit = 20)

    {

        query = (query ?? "").Trim();

        limit = Math.Clamp(limit, 1, 50);

        var catalog = GetCatalog();



        IEnumerable<ProcessCatalogEntry> filtered = catalog;

        if (!string.IsNullOrWhiteSpace(systemFilter))

            filtered = filtered.Where(c => c.System.Equals(systemFilter, StringComparison.OrdinalIgnoreCase));



        return SearchInternal(query, filtered, limit);

    }



    private ProcessAnalysisSearchResult SearchInternal(

        string? query,

        IEnumerable<ProcessCatalogEntry> filtered,

        int limit)

    {

        query = (query ?? "").Trim();

        var list = filtered as IReadOnlyList<ProcessCatalogEntry> ?? filtered.ToList();



        if (string.IsNullOrWhiteSpace(query))

        {

            var recent = list.Take(limit).ToList();

            return new ProcessAnalysisSearchResult("", recent.Count, recent);

        }



        var tokens = Tokenize(query);

        var scored = list

            .Select(c => (Entry: c, Score: Score(c, query, tokens)))

            .Where(x => x.Score > 0)

            .OrderByDescending(x => x.Score)

            .ThenBy(x => x.Entry.Name, StringComparer.OrdinalIgnoreCase)

            .Take(limit)

            .Select(x => x.Entry)

            .ToList();



        return new ProcessAnalysisSearchResult(query, scored.Count, scored);

    }



    public ProcessCatalogEntry? GetById(string id)

        => GetCatalog().FirstOrDefault(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase));



    private IReadOnlyList<ProcessCatalogEntry> GetRecuperaCatalog()

    {

        lock (_lock)

        {

            if (_recuperaCache != null)

                return _recuperaCache;



            try

            {

                if (_catalogStore.HasDataAsync(CancellationToken.None).GetAwaiter().GetResult())

                {

                    _recuperaCache = _catalogStore.GetAllAsync(CancellationToken.None).GetAwaiter().GetResult();

                    return _recuperaCache;

                }

            }

            catch

            {

                // tabela ausente ou banco indisponivel — fallback filesystem

            }



            try

            {

                _recuperaCache = ProcessCatalogBuilder.BuildRecuperaOnly(_options);

            }

            catch (Exception ex)

            {

                throw new InvalidOperationException(

                    $"Falha ao montar catalogo Recupera. Verifique ProcessAnalysis:ProgramasRoot ({_options.ProgramasRoot}) ou aguarde sync do worker. Detalhe: {ex.Message}",

                    ex);

            }



            return _recuperaCache;

        }

    }



    private IReadOnlyList<ProcessCatalogEntry> GetCatalog()

    {

        lock (_lock)

        {

            if (_cache != null)

                return _cache;



            try

            {

                _cache = ProcessCatalogBuilder.Build(_options);

            }

            catch (Exception ex)

            {

                throw new InvalidOperationException(

                    $"Falha ao montar catalogo de processos. Verifique ProcessAnalysis:ProgramasRoot ({_options.ProgramasRoot}). Detalhe: {ex.Message}",

                    ex);

            }



            return _cache;

        }

    }



    private static int Score(ProcessCatalogEntry entry, string rawQuery, IReadOnlyList<string> tokens)

    {

        var score = 0;

        var name = entry.Name.ToUpperInvariant();

        var q = rawQuery.ToUpperInvariant();



        if (name.Equals(q, StringComparison.Ordinal))

            score += 200;

        else if (name.StartsWith(q, StringComparison.Ordinal))

            score += 120;

        else if (name.Contains(q, StringComparison.Ordinal))

            score += 80;



        foreach (var token in tokens)

        {

            if (name.Contains(token, StringComparison.Ordinal))

                score += 30;

            if (entry.Method?.Contains(token, StringComparison.OrdinalIgnoreCase) == true)

                score += 15;

            if (entry.Summary.Contains(token, StringComparison.OrdinalIgnoreCase))

                score += 10;

            foreach (var d in entry.Details)

            {

                if (d.Contains(token, StringComparison.OrdinalIgnoreCase))

                    score += 5;

            }

        }



        return score;

    }



    private static List<string> Tokenize(string query)

    {

        return query

            .ToUpperInvariant()

            .Split(new[] { ' ', ',', ';', '/', '\\', '-', '_', '.', '|' }, StringSplitOptions.RemoveEmptyEntries)

            .Where(t => t.Length >= 2)

            .Distinct(StringComparer.Ordinal)

            .ToList();

    }

}


