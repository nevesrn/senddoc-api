using System.Globalization;
using System.Text.RegularExpressions;

namespace SendDoc.Api.Services.HapvidaBoletos;

internal static class HapvidaBoletoFormatHelpers
{
    public static string FormatData(string valor)
    {
        valor ??= "";
        if (valor.Length == 0) return "";

        if (valor.Length == 6)
        {
            var sb = new System.Text.StringBuilder();
            for (var i = 0; i < valor.Length; i++)
            {
                if (i == 2 || i == 4) sb.Append('/');
                if (i == 4)
                    sb.Append("20").Append(valor[i]);
                else
                    sb.Append(valor[i]);
            }
            return sb.ToString();
        }

        var outStr = new System.Text.StringBuilder();
        for (var i = 0; i < valor.Length; i++)
        {
            if (i == 2 || i == 4) outStr.Append('/');
            outStr.Append(valor[i]);
        }
        return outStr.ToString();
    }

    public static string ValorMoeda(string valor)
    {
        valor = (valor ?? "").Trim();
        if (valor.Length < 2) return "0," + valor.PadLeft(2, '0');

        var inteiro = valor[..^2];
        var centavos = valor[^2..];
        if (!long.TryParse(inteiro, out var n)) n = 0;
        var formatted = n.ToString("N0", new CultureInfo("pt-BR"));
        return formatted + "," + centavos;
    }

    public static string AlinE(string str, int tam)
    {
        str ??= "";
        if (str.Length >= tam) return str[..tam];
        return str + new string(' ', tam - str.Length);
    }

    public static string AlinD(string str, int tam)
    {
        str ??= "";
        if (str.Length >= tam) return str[^tam..];
        return new string(' ', tam - str.Length) + str;
    }

    public static string BuscaMes(string mes) => mes switch
    {
        "01" => "JANEIRO",
        "02" => "FEVEREIRO",
        "03" => "MARÇO",
        "04" => "ABRIL",
        "05" => "MAIO",
        "06" => "JUNHO",
        "07" => "JULHO",
        "08" => "AGOSTO",
        "09" => "SETEMBRO",
        "10" => "OUTUBRO",
        "11" => "NOVEMBRO",
        "12" => "DEZEMBRO",
        _ => ""
    };

    public static bool IsValidEmail(string email)
    {
        if (string.IsNullOrWhiteSpace(email)) return false;
        try
        {
            return Regex.IsMatch(email.Trim(),
                @"^[^@\s]+@[^@\s]+\.[^@\s]+$",
                RegexOptions.IgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static string PadDctc(string? dctc)
    {
        dctc ??= " ";
        while (dctc.Length < 50) dctc += " ";
        return dctc;
    }

    public static string SafeSub(string line, int start0, int length)
    {
        if (string.IsNullOrEmpty(line) || start0 >= line.Length) return "";
        var len = Math.Min(length, line.Length - start0);
        return line.Substring(start0, len);
    }

    public static DateTime ParseVencimentoFromLine2(string line)
    {
        var raw = SafeSub(line, 1, 8);
        if (raw.Length == 8 && DateTime.TryParseExact(raw, "ddMMyyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
            return dt;
        return new DateTime(1997, 10, 7);
    }

    public static bool ValidaCep(string cep)
        => Regex.IsMatch(cep ?? "", @"^[0-9]{5}-[0-9]{3}$");

    public static string AcertaCep(string cep)
    {
        cep ??= "";
        if (cep.Trim() == "-") return "00000-000";

        var p1 = SafeSub(cep, 0, 5).Trim();
        var p2 = SafeSub(cep, 6, 3).Trim().Replace("-", "");

        if (string.IsNullOrEmpty(p1)) p1 = "00000";
        if (string.IsNullOrEmpty(p2)) p2 = "000";

        var left = int.TryParse(p1, out var n1) ? n1.ToString().PadLeft(5, '0') : p1.PadLeft(5, '0');
        var right = int.TryParse(p2, out var n2) ? n2.ToString().PadLeft(3, '0') : p2.PadLeft(3, '0');
        return left + "-" + right;
    }

    /// <summary>Paridade ClSFormat.contador_11 — zeros à esquerda até 11 dígitos.</summary>
    public static string Contador11(string cont)
    {
        if (!long.TryParse((cont ?? "").Trim(), out var n))
            n = 0;
        return n.ToString().PadLeft(11, '0');
    }
}
