namespace SendDoc.Api.Services.HapvidaBoletos;

/// <summary>
/// Testes de gráfica exigidos pela remessa: 53/54 pelo arquivo COP, e-mail/impresso pelo S/N da linha 11.
/// S = só e-mail; N = só impresso no teste; S+N = os dois. Fonte: canal 11 col. 78.
/// Tipo BE (carta): nunca pede e-mail — só Imp e/ou COP Imp.
/// </summary>
internal static class HapvidaRemessaTestes
{
    public static bool EhBe(string? tipoLote) =>
        string.Equals(tipoLote, "BE", StringComparison.OrdinalIgnoreCase);

    public static HashSet<string> ModalidadesEsperadas(
        IReadOnlyCollection<HapvidaRemessaArquivoRow> arquivos,
        string? tipoLote = null)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.Equals(tipoLote, "PJ", StringComparison.OrdinalIgnoreCase))
        {
            AddGrupoSemCanal(keys, arquivos, cop: false, especie: 53);
            AddGrupoSemCanal(keys, arquivos, cop: true, especie: 54);
            return keys;
        }
        if (EhBe(tipoLote))
        {
            if (arquivos.Any(a => !a.EhCop)) keys.Add("I-53");
            if (arquivos.Any(a => a.EhCop)) keys.Add("I-54");
            if (keys.Count == 0) keys.Add("I-53");
            return keys;
        }

        AddGrupo(keys, arquivos, cop: false, especie: 53);
        AddGrupo(keys, arquivos, cop: true, especie: 54);
        return keys;
    }

    public static bool Exige(
        IReadOnlyCollection<HapvidaRemessaArquivoRow> arquivos,
        string tpEnvio,
        int tpEspecie,
        string? tipoLote = null)
    {
        var expected = ModalidadesEsperadas(arquivos, tipoLote);
        if (EhBe(tipoLote) && string.Equals(tpEnvio, "E", StringComparison.OrdinalIgnoreCase))
            return false;
        if (expected.Count == 0) return true;
        return expected.Contains($"{tpEnvio}-{tpEspecie}");
    }

    private static void AddGrupoSemCanal(
        HashSet<string> keys,
        IReadOnlyCollection<HapvidaRemessaArquivoRow> arquivos,
        bool cop,
        int especie)
    {
        var grupo = arquivos.Where(a => a.EhCop == cop).ToList();
        if (grupo.Count == 0) return;
        keys.Add($"I-{especie}");
        if (grupo.Any(a => a.TemEmailLinha11 != false))
            keys.Add($"E-{especie}");
    }

    private static void AddGrupo(
        HashSet<string> keys,
        IReadOnlyCollection<HapvidaRemessaArquivoRow> arquivos,
        bool cop,
        int especie)
    {
        var grupo = arquivos.Where(a => a.EhCop == cop).ToList();
        if (grupo.Count == 0) return;

        var hasS = grupo.Any(a => a.TemEnvioS == true);
        var hasN = grupo.Any(a => a.TemEnvioN == true);
        var knowsSn = grupo.Any(a => a.TemEnvioS.HasValue || a.TemEnvioN.HasValue);

        bool exigeEmail;
        bool exigeCarta;
        if (knowsSn && (hasS || hasN))
        {
            exigeEmail = hasS;
            exigeCarta = hasN;
        }
        else
        {
            exigeCarta = true;
            exigeEmail = grupo.Any(a => a.TemEmailLinha11 != false);
        }

        if (exigeCarta) keys.Add($"I-{especie}");
        if (exigeEmail) keys.Add($"E-{especie}");
    }
}
