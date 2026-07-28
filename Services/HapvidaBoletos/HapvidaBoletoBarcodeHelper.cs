namespace SendDoc.Api.Services.HapvidaBoletos;

/// <summary>
/// Paridade com HAPVIDA_BOLETO_ESPECIAL (ClsHapvida_Email.vb): banco_id linha 2 pos. 230 + empresa linha A pos. 257.
/// </summary>
internal static class HapvidaBoletoBarcodeHelper
{
    public static void ApplyBancoFromLine2(string bancoId, Action<string> setIdBanco, Action<string> setCarteira, HapvidaBoletoBankHelper banco)
    {
        string idBanco;
        string carteira;

        if (bancoId is "1" or "8")
        {
            idBanco = "001";
            carteira = "17";
        }
        else if (bancoId == "6")
        {
            idBanco = "237";
            carteira = "09";
        }
        else if (bancoId == "9")
        {
            idBanco = "033";
            carteira = "101";
        }
        else
        {
            return;
        }

        setIdBanco(idBanco);
        setCarteira(carteira);
        banco.Banco = idBanco;
    }

    /// <returns>Campo livre para MontaCodBarras, ou null se combinação não mapeada no VB.</returns>
    public static string? MontaCampoLivre(string linha, string bancoId, string empresa, string carteira)
    {
        if (bancoId is "1" or "8")
        {
            var nossoNum = HapvidaBoletoFormatHelpers.SafeSub(linha, 138, 17);
            return "000000" + nossoNum + carteira;
        }

        if (empresa == "H" && bancoId == "6")
        {
            var nossoNum = HapvidaBoletoFormatHelpers.SafeSub(linha, 143, 11);
            return "2367" + carteira + HapvidaBoletoFormatHelpers.Contador11(nossoNum) + "0011302" + "0";
        }

        if (empresa == "I" && bancoId == "6")
        {
            var nossoNum = HapvidaBoletoFormatHelpers.SafeSub(linha, 143, 11);
            return "2374" + carteira + HapvidaBoletoFormatHelpers.Contador11(nossoNum) + "0003724" + "0";
        }

        if (empresa == "P" && bancoId == "9")
        {
            var nossoNum = HapvidaBoletoFormatHelpers.SafeSub(linha, 142, 13);
            return "9" + "0320883" + nossoNum + "0" + carteira;
        }

        if (empresa == "C" && bancoId == "9")
        {
            var nossoNum = HapvidaBoletoFormatHelpers.SafeSub(linha, 142, 13);
            return "9" + "7381549" + nossoNum + "0" + carteira;
        }

        if (empresa == "N" && bancoId == "6")
        {
            var nossoNum = HapvidaBoletoFormatHelpers.SafeSub(linha, 143, 11);
            return "0562" + carteira + HapvidaBoletoFormatHelpers.Contador11(nossoNum) + "0047234" + "0";
        }

        if (empresa == "I" && bancoId == "9")
        {
            var nossoNum = HapvidaBoletoFormatHelpers.SafeSub(linha, 142, 13);
            return "9" + "1468693" + nossoNum + "0" + carteira;
        }

        if (empresa == "H" && bancoId == "9")
        {
            var nossoNum = HapvidaBoletoFormatHelpers.SafeSub(linha, 142, 13);
            return "9" + "8216967" + nossoNum + "0" + carteira;
        }

        return null;
    }
}
