using System.Drawing;

namespace SendDoc.Api.Services.Expedicao;

public static class ExpedicaoArMotivoDevolucao
{
    public const string SemDevolucao = "Sem devolução";
    public const string SufixoDevolucao = " - Devolução ao remetente";

    public static IEnumerable<string> TextosFinais => Nomes.Select(Formatar);

    public static string Formatar(string nome) => nome + SufixoDevolucao;

    public static readonly string[] Nomes =
    [
        "Mudou-se",
        "Endereço insuficiente",
        "Não existe o número",
        "Desconhecido",
        "Recusado",
        "Não procurado",
        "Ausente",
        "Falecido",
        "Outros"
    ];

    private static readonly (double X, double Y)[] Caixas =
    [
        (0.399, 0.532),
        (0.399, 0.575),
        (0.399, 0.616),
        (0.399, 0.662),
        (0.581, 0.532),
        (0.581, 0.575),
        (0.581, 0.616),
        (0.581, 0.662),
        (0.399, 0.709)
    ];

    public static string? Ler(byte[] jpeg)
    {
        if (jpeg.Length < 3 || jpeg[0] != 0xFF || jpeg[1] != 0xD8 || jpeg[2] != 0xFF)
            return null;

        using var ms = new MemoryStream(jpeg, writable: false);
        using var bmp = new Bitmap(ms);
        var scores = new double[Nomes.Length];
        for (var i = 0; i < Nomes.Length; i++)
            scores[i] = Escuro(bmp, Caixas[i].X, Caixas[i].Y);

        var ordenado = scores.OrderBy(v => v).ToArray();
        var mediana = ordenado[ordenado.Length / 2];
        var melhor = 0;
        for (var i = 1; i < scores.Length; i++)
        {
            if (scores[i] > scores[melhor])
                melhor = i;
        }

        if (scores[melhor] >= 35 && scores[melhor] - mediana >= 10)
            return Nomes[melhor];
        return null;
    }

    public static bool EhStatusGerado(string? status)
    {
        var texto = (status ?? "").Trim();
        if (texto.Length == 0)
            return false;
        if (texto.Equals(SemDevolucao, StringComparison.OrdinalIgnoreCase))
            return true;
        if (texto.EndsWith(SufixoDevolucao, StringComparison.OrdinalIgnoreCase))
            return true;
        return Nomes.Any(nome => texto.Equals(nome, StringComparison.OrdinalIgnoreCase));
    }

    private static double Escuro(Bitmap bmp, double fx, double fy)
    {
        var size = Math.Max(28, (int)(bmp.Width * 0.024));
        var x0 = Math.Clamp((int)(bmp.Width * fx) - size / 2, 0, Math.Max(0, bmp.Width - size));
        var y0 = Math.Clamp((int)(bmp.Height * fy) - size / 2, 0, Math.Max(0, bmp.Height - size));
        var escuros = 0;
        var total = 0;
        for (var y = y0; y < y0 + size && y < bmp.Height; y++)
        {
            for (var x = x0; x < x0 + size && x < bmp.Width; x++)
            {
                var cor = bmp.GetPixel(x, y);
                total++;
                if ((cor.R + cor.G + cor.B) / 3 < 110)
                    escuros++;
            }
        }

        return total == 0 ? 0 : 100.0 * escuros / total;
    }
}
