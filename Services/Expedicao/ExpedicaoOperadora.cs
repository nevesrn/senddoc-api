namespace SendDoc.Api.Services.Expedicao;

public static class ExpedicaoOperadora
{
    public const int TamanhoIdentificador = 15;
    public const int TamanhoPrefixo = 10;

    // Novos prefixos entram aqui. O que nao estiver na lista aparece como o proprio codigo.
    private static readonly Dictionary<string, string> Nomes = new(StringComparer.Ordinal)
    {
        ["0065633040"] = "Hapvida",
    };

    public static (string? Identificador, string? Operadora) Resolve(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return (null, null);

        var texto = raw.Trim();
        var prefixo = texto.Length <= TamanhoPrefixo ? texto : texto[..TamanhoPrefixo];
        var identificador = texto.Length <= TamanhoIdentificador ? texto : texto[..TamanhoIdentificador];
        var operadora = Nomes.TryGetValue(prefixo, out var nome) ? nome : prefixo;
        return (identificador, operadora);
    }
}
