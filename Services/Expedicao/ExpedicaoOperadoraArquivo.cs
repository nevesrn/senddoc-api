namespace SendDoc.Api.Services.Expedicao;

public static class ExpedicaoOperadoraArquivo
{
    public static string Nome(string? arquivo)
    {
        var letra = Letra(arquivo);
        return letra switch
        {
            "H" or "M" => "HAPVIDA",
            "N" => "NDI MINAS",
            "I" => "NDI SP",
            "C" => "CCG",
            "P" => "CLINIPAM",
            "" => "",
            _ => letra
        };
    }

    public static string? FiltroSql(string? operadora)
    {
        return (operadora ?? "").Trim().ToUpperInvariant() switch
        {
            "" or "TODOS" or "TODAS" => null,
            "HAPVIDA" => "UPPER(LEFT(LTRIM(RTRIM(Arquivo)), 1)) IN (N'H', N'M')",
            "NDI MINAS" => "UPPER(LEFT(LTRIM(RTRIM(Arquivo)), 1)) = N'N'",
            "NDI SP" => "UPPER(LEFT(LTRIM(RTRIM(Arquivo)), 1)) = N'I'",
            "CCG" => "UPPER(LEFT(LTRIM(RTRIM(Arquivo)), 1)) = N'C'",
            "CLINIPAM" => "UPPER(LEFT(LTRIM(RTRIM(Arquivo)), 1)) = N'P'",
            _ => "1 = 0"
        };
    }

    public static bool UsaContaHapvida(string? arquivo)
    {
        var letra = Letra(arquivo);
        return letra is "H" or "M";
    }

    private static string Letra(string? arquivo)
    {
        var nome = (arquivo ?? "").Trim();
        if (nome.Length == 0)
            return "";
        return char.ToUpperInvariant(nome[0]).ToString();
    }
}
