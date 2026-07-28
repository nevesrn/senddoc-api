namespace SendDoc.Api;

internal static class ComunicadosEspeciaisSqlExpressions
{
    public const string TipoProduto = @"
COALESCE(
    NULLIF(LTRIM(RTRIM(r.TipoProduto)), ''),
    NULLIF(LTRIM(RTRIM(l.Tipo)), ''),
    CASE WHEN LTRIM(RTRIM(ISNULL(r.Cnpj, ''))) = '00000000000000' THEN N'INADIMPLENCIA' ELSE N'IMOTIVADO' END
)";

    public static string BuildMotivoFilter(string motivo) => motivo switch
    {
        "imotivada" => $" AND {TipoProduto} = N'IMOTIVADO' ",
        "inadimplencia" => $" AND {TipoProduto} = N'INADIMPLENCIA' ",
        "comunicado" => $" AND {TipoProduto} = N'COMUNICADO' ",
        _ => ""
    };
}
