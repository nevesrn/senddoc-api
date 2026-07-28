namespace SendDoc.Api.Services.HapvidaBoletos;

internal sealed class HapvidaBoletoBankHelper
{
    public string Banco { get; set; } = "033";

    public string MontaLinha(string codbarras)
    {
        var bloco1 = codbarras[..4] + codbarras[19] + "." + codbarras.Substring(20, 4) +
                     CalculoDv10(codbarras[..4] + codbarras[19] + codbarras.Substring(20, 4)).Trim();
        var bloco2 = codbarras.Substring(24, 5) + "." + codbarras.Substring(29, 5) +
                     CalculoDv10(codbarras.Substring(24, 5) + codbarras.Substring(29, 5)).Trim();
        var bloco3 = codbarras.Substring(34, 5) + "." + codbarras.Substring(39, 5) +
                     CalculoDv10(codbarras.Substring(34, 5) + codbarras.Substring(39, 5)).Trim();
        var bloco4 = codbarras.Substring(5, 14);
        return $"{bloco1} {bloco2} {bloco3} {codbarras[4]} {bloco4}";
    }

    public string MontaCodBarras(string banco, string moeda, string valor, DateTime vencimento, string livre)
    {
        var fator = 0;
        if (vencimento.Date != new DateTime(1997, 10, 7))
        {
            var database = new DateTime(1997, 10, 7);
            fator = (vencimento.Date - database).Days;
            if (fator > 9999) fator = (fator - 10000) + 1000;
        }

        var codigoSequencia = banco + moeda + fator.ToString("D4") + valor + livre;
        var dac = CalculaDvCodBarras(codigoSequencia);
        return codigoSequencia[..4] + dac + codigoSequencia[4..];
    }

    private static int CalculaDvCodBarras(string sequencia)
    {
        var intMultiplicador = 2;
        var intTotalNumero = 0;
        for (var intContador = 1; intContador <= 43; intContador++)
        {
            var caracter = sequencia[^intContador];
            if (intMultiplicador > 9)
            {
                intMultiplicador = 2;
            }
            intTotalNumero += (caracter - '0') * intMultiplicador;
            intMultiplicador++;
        }

        var intResto = intTotalNumero % 11;
        var intresultado = 11 - intResto;
        return intresultado is 10 or 11 ? 1 : intresultado;
    }

    private static string CalculoDv10(string strNumero)
    {
        if (string.IsNullOrEmpty(strNumero) || !strNumero.All(char.IsDigit))
            return "";

        var intMultiplicador = 2;
        var intTotalNumero = 0;
        for (var i = strNumero.Length - 1; i >= 0; i--)
        {
            var intNumero = (strNumero[i] - '0') * intMultiplicador;
            if (intNumero > 9)
                intNumero = (intNumero / 10) + (intNumero % 10);
            intTotalNumero += intNumero;
            intMultiplicador = intMultiplicador == 2 ? 1 : 2;
        }

        var dezenaSuperior = intTotalNumero < 10
            ? 10
            : 10 * ((intTotalNumero / 10) + 1);
        var intResto = dezenaSuperior - intTotalNumero;
        return intResto == 10 ? "0" : intResto.ToString();
    }
}
