namespace SendDoc.Api.Services;

public static class CertificateStoragePaths
{
    public static string GetNotificacaoJoinPrefix(IConfiguration configuration) =>
        (configuration["CertificadoStorage:NotificacaoJoinPrefix"]
         ?? configuration["AzureStorage:NotificacaoJoinPrefix"]
         ?? "NOTIFICACAO").Trim().Trim('/');

    public static string GetComunicadosPrefix(IConfiguration configuration) =>
        (configuration["CertificadoStorage:ComunicadosPrefix"]
         ?? configuration["ComunicadosEspeciaisImport:JoinBlobPrefix"]
         ?? "COMUNICADOS").Trim().Trim('/');

    public static string GetTelegramasPrefix(IConfiguration configuration) =>
        (configuration["Telegrama:JoinBlobPrefix"] ?? "TELEGRAMAS").Trim().Trim('/');

    /// <summary>Raizes JOIN: NOTIFICACAO (blob novo) e NOT PROCESSANDO/JOIN (layout legado no blob/share).</summary>
    public static IReadOnlyList<string> GetNotificationJoinRoots(IConfiguration configuration)
    {
        var prefix = GetNotificacaoJoinPrefix(configuration);
        var roots = new List<string> { prefix };

        if (configuration.GetValue("CertificadoStorage:IncludeLegacyFileShareJoinPaths", true))
        {
            roots.Add("NOT PROCESSANDO/JOIN");
            roots.Add("NOT PROCESSADO/JOIN");
        }

        return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string? ExtractOriginalNotificationFolderName(string? arquivoOriginal)
    {
        var s = (arquivoOriginal ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(s))
            return null;

        var fileName = s.Replace('\\', '/')
            .Trim('/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault();

        if (string.IsNullOrWhiteSpace(fileName))
            return null;

        // NT.SP.PM.08082025160738PME.TXT_EMAIL.TXT -> NT.SP.PM.08082025160738PME.TXT_EMAIL
        if (fileName.EndsWith(".TXT", StringComparison.OrdinalIgnoreCase))
            fileName = fileName[..^4];

        return fileName;
    }

    public static List<string> BuildNotificationJsonFileNames(string raw)
    {
        var s = (raw ?? string.Empty).Trim();
        var list = new List<string>();
        if (s.EndsWith(".json", StringComparison.Ordinal) || s.EndsWith(".Json", StringComparison.Ordinal))
        {
            list.Add(s);
            if (!s.StartsWith("N", StringComparison.OrdinalIgnoreCase))
            {
                var idx = s.LastIndexOf('.');
                if (idx > 0)
                    list.Add("N" + s[..idx] + s[idx..]);
            }
        }
        else
        {
            var baseName = s.StartsWith("N", StringComparison.OrdinalIgnoreCase) ? s : "N" + s;
            list.Add(baseName + ".json");
            list.Add(baseName + ".Json");
            list.Add(baseName + ".JSON");
        }

        return list.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Normaliza codigo/hash de comunicado especial para stem sem pasta nem extensao.
    /// </summary>
    public static string NormalizeComunicadoJsonStem(string raw)
    {
        var s = (raw ?? string.Empty).Trim().TrimStart('/');
        foreach (var prefix in new[] { "COMUNICADOS/", "COMUNICADOS_IMPORT/" })
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                s = s[prefix.Length..];
        }

        var fileName = s.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? s;
        if (fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            fileName = fileName[..fileName.LastIndexOf('.')];

        return fileName.Trim();
    }

    public static string NormalizeTelegramaJsonStem(string raw)
    {
        var s = (raw ?? string.Empty).Trim().TrimStart('/');
        foreach (var prefix in new[] { "TELEGRAMAS/", "TELEGRAMA/" })
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                s = s[prefix.Length..];
        }

        var fileName = s.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? s;
        if (fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            fileName = fileName[..fileName.LastIndexOf('.')];

        return fileName.Trim();
    }

    public static List<string> BuildTelegramaJsonCandidates(string raw, IConfiguration configuration)
    {
        var stem = NormalizeTelegramaJsonStem(raw);
        if (string.IsNullOrWhiteSpace(stem))
            return new List<string>();

        var prefix = GetTelegramasPrefix(configuration);
        var ordered = new List<string>();
        AddCandidate(ordered, $"{prefix}/{stem}.json");
        AddCandidate(ordered, $"{prefix}/{stem.ToUpperInvariant()}.json");
        AddCandidate(ordered, $"{prefix}/{stem.ToLowerInvariant()}.json");
        AddCandidate(ordered, $"{stem}.json");
        return ordered;
    }

    /// <summary>
    /// Caminhos JOIN de comunicados especiais. Azure Blob e case-sensitive:
    /// a24dea....json e A24DEA....JSON sao objetos distintos.
    /// </summary>
    public static List<string> BuildComunicadoJsonCandidates(string raw, IConfiguration configuration)
    {
        var stem = NormalizeComunicadoJsonStem(raw);
        if (string.IsNullOrWhiteSpace(stem))
            return new List<string>();

        var lowerStem = stem.ToLowerInvariant();
        var upperStem = stem.ToUpperInvariant();

        var prefixes = new List<string> { GetComunicadosPrefix(configuration) };
        var joinPrefix = configuration.GetSection("ComunicadosEspeciaisImport:JoinBlobPrefix").Value?.Trim().Trim('/');
        if (!string.IsNullOrWhiteSpace(joinPrefix))
            prefixes.Add(joinPrefix.Trim('/'));

        var ordered = new List<string>();
        foreach (var prefix in prefixes.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // Producao Azure: hash MAIUSCULO + .json minusculo e o mais comum (blob e case-sensitive).
            AddCandidate(ordered, $"{prefix}/{upperStem}.json");
            AddCandidate(ordered, $"{prefix}/{lowerStem}.json");
            AddCandidate(ordered, $"{prefix}/{upperStem}.JSON");
            AddCandidate(ordered, $"{prefix}/{lowerStem}.JSON");
            AddCandidate(ordered, $"{prefix}/{upperStem}.Json");
            AddCandidate(ordered, $"{prefix}/{lowerStem}.Json");

            if (!string.Equals(stem, lowerStem, StringComparison.Ordinal) && !string.Equals(stem, upperStem, StringComparison.Ordinal))
            {
                AddCandidate(ordered, $"{prefix}/{stem}.json");
                AddCandidate(ordered, $"{prefix}/{stem}.Json");
                AddCandidate(ordered, $"{prefix}/{stem}.JSON");
            }
        }

        AddCandidate(ordered, $"{upperStem}.json");
        AddCandidate(ordered, $"{lowerStem}.json");
        AddCandidate(ordered, $"{upperStem}.JSON");
        AddCandidate(ordered, $"{lowerStem}.JSON");

        return ordered;
    }

    /// <summary>
    /// 1) Pasta exata do banco + N{id}.json em todas as raizes JOIN.
    /// 2) Demais extensoes, Legacy, raiz. Variantes de caixa so no .json e Legacy.
    /// </summary>
    public static List<string> BuildNotificationJsonCandidates(string raw, string? arquivoOriginal, IConfiguration configuration)
    {
        var jsonNames = BuildNotificationJsonFileNames(raw);
        var primaryJson = jsonNames.FirstOrDefault(n => n.EndsWith(".json", StringComparison.Ordinal))
            ?? jsonNames[0];
        var alternateJsonNames = jsonNames.Where(n => !string.Equals(n, primaryJson, StringComparison.Ordinal)).ToList();

        var originalFolder = ExtractOriginalNotificationFolderName(arquivoOriginal);
        var joinRoots = GetNotificationJoinRoots(configuration);
        var notificacaoPrefix = GetNotificacaoJoinPrefix(configuration);
        var ordered = new List<string>();

        if (!string.IsNullOrWhiteSpace(originalFolder))
        {
            foreach (var joinRoot in joinRoots)
                AddCandidate(ordered, $"{joinRoot}/{originalFolder}/{primaryJson}");

            foreach (var jsonName in alternateJsonNames)
            {
                foreach (var joinRoot in joinRoots)
                    AddCandidate(ordered, $"{joinRoot}/{originalFolder}/{jsonName}");
            }
        }

        foreach (var jsonName in jsonNames)
        {
            foreach (var joinRoot in joinRoots)
                AddCandidate(ordered, $"{joinRoot}/Legacy/{jsonName}");
        }

        foreach (var jsonName in jsonNames)
            AddCandidate(ordered, $"{notificacaoPrefix}/{jsonName}");

        foreach (var jsonName in jsonNames)
            AddCandidate(ordered, jsonName);

        return ExpandNotificationCandidatePaths(ordered);
    }

    public static string NormalizeBlobPath(string blobName)
    {
        var normalized = (blobName ?? string.Empty).Replace("\\", "/").TrimStart('/');
        return string.IsNullOrWhiteSpace(normalized) ? normalized : normalized;
    }

    public static bool HasAbsoluteStoragePrefix(string path) =>
        path.StartsWith("COMUNICADOS/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("COMUNICADOS_IMPORT/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("NOTIFICACAO/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("NOT PROCESSANDO/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("NOT PROCESSADO/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("FILA/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("TELEGRAMAS/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("HAPVIDA_", StringComparison.OrdinalIgnoreCase);

    public static List<string> ExpandCaseCandidatePaths(IEnumerable<string> paths)
    {
        var result = new List<string>();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;

            foreach (var variant in ExpandFilenameCaseVariants(NormalizeBlobPath(path)))
                AddCandidate(result, variant);
        }

        return result;
    }

    public static List<string> ExpandNotificationCandidatePaths(IEnumerable<string> paths)
    {
        var result = new List<string>();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
                continue;

            var normalized = NormalizeBlobPath(path);
            AddCandidate(result, normalized);

            foreach (var variant in ExpandNotificationPathCaseVariants(normalized))
                AddCandidate(result, variant);
        }

        return result;
    }

    private static IEnumerable<string> ExpandNotificationPathCaseVariants(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            yield break;

        if (HasKnownFileExtension(segments[^1]))
        {
            foreach (var fileVariant in FilenameSegmentCaseVariants(segments[^1]))
            {
                if (string.Equals(fileVariant, segments[^1], StringComparison.Ordinal))
                    continue;

                var copy = (string[])segments.Clone();
                copy[^1] = fileVariant;
                yield return string.Join('/', copy);
            }
        }

        for (var i = 0; i < segments.Length; i++)
        {
            if (!segments[i].Equals("Legacy", StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (var legacyVariant in new[] { "Legacy", "LEGACY", "legacy" })
            {
                if (string.Equals(segments[i], legacyVariant, StringComparison.Ordinal))
                    continue;

                var copy = (string[])segments.Clone();
                copy[i] = legacyVariant;
                yield return string.Join('/', copy);
            }
        }
    }

    public static IEnumerable<string> ExpandFilenameCaseVariants(string blobPath)
    {
        var normalized = NormalizeBlobPath(blobPath);
        if (string.IsNullOrWhiteSpace(normalized))
            yield break;

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            yield break;

        if (segments.Length == 1)
        {
            foreach (var variant in SegmentCaseVariants(segments[0], isStoragePrefix: false))
                yield return variant;
            yield break;
        }

        var variantSegments = new List<string>[segments.Length];
        for (var i = 0; i < segments.Length; i++)
        {
            var isPrefix = i == 0 && IsKnownStoragePrefix(segments[i]);
            variantSegments[i] = PathSegmentCaseVariants(segments[i], isPrefix).ToList();
        }

        foreach (var combo in CartesianSegmentCombinations(variantSegments))
            yield return string.Join('/', combo);
    }

    private static IEnumerable<string> PathSegmentCaseVariants(string segment, bool isStoragePrefix)
    {
        if (isStoragePrefix || !HasKnownFileExtension(segment))
        {
            foreach (var variant in SegmentCaseVariants(segment, isStoragePrefix))
                yield return variant;
            yield break;
        }

        foreach (var variant in FilenameSegmentCaseVariants(segment))
            yield return variant;
    }

    private static bool HasKnownFileExtension(string segment)
    {
        var dot = segment.LastIndexOf('.');
        if (dot <= 0 || dot >= segment.Length - 1)
            return false;

        var ext = segment[(dot + 1)..];
        return ext.Equals("json", StringComparison.OrdinalIgnoreCase)
               || ext.Equals("txt", StringComparison.OrdinalIgnoreCase)
               || ext.Equals("html", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> FilenameSegmentCaseVariants(string segment)
    {
        var dot = segment.LastIndexOf('.');
        var baseName = segment[..dot];
        var ext = segment[(dot + 1)..];

        var baseVariants = SegmentCaseVariants(baseName, isStoragePrefix: false).Distinct(StringComparer.Ordinal).ToList();
        var extVariants = KnownExtensionVariants(ext).Distinct(StringComparer.Ordinal).ToList();

        foreach (var baseVariant in baseVariants)
        {
            foreach (var extVariant in extVariants)
                yield return $"{baseVariant}.{extVariant}";
        }
    }

    private static IEnumerable<string> KnownExtensionVariants(string ext)
    {
        yield return ext;

        if (!ext.Equals("json", StringComparison.OrdinalIgnoreCase))
            yield break;

        yield return "json";
        yield return "Json";
        yield return "JSON";
    }

    private static bool IsKnownStoragePrefix(string segment) =>
        segment.Equals("NOTIFICACAO", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("COMUNICADOS", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("COMUNICADOS_IMPORT", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("NOT PROCESSANDO", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("NOT PROCESSADO", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("FILA", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("TELEGRAMAS", StringComparison.OrdinalIgnoreCase)
        || segment.StartsWith("HAPVIDA_", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> SegmentCaseVariants(string segment, bool isStoragePrefix)
    {
        yield return segment;
        if (isStoragePrefix)
            yield break;

        var upper = segment.ToUpperInvariant();
        if (!string.Equals(segment, upper, StringComparison.Ordinal))
            yield return upper;

        var lower = segment.ToLowerInvariant();
        if (!string.Equals(segment, lower, StringComparison.Ordinal))
            yield return lower;
    }

    private static IEnumerable<string[]> CartesianSegmentCombinations(IReadOnlyList<List<string>> variantSegments)
    {
        var indices = new int[variantSegments.Count];
        while (true)
        {
            var combo = new string[variantSegments.Count];
            for (var i = 0; i < variantSegments.Count; i++)
                combo[i] = variantSegments[i][indices[i]];
            yield return combo;

            var carry = variantSegments.Count - 1;
            while (carry >= 0)
            {
                indices[carry]++;
                if (indices[carry] < variantSegments[carry].Count)
                    break;
                indices[carry] = 0;
                carry--;
            }

            if (carry < 0)
                yield break;
        }
    }

    private static void AddCandidate(List<string> list, string path)
    {
        var normalized = NormalizeBlobPath(path);
        if (string.IsNullOrWhiteSpace(normalized))
            return;

        if (!list.Contains(normalized, StringComparer.Ordinal))
            list.Add(normalized);
    }
}
