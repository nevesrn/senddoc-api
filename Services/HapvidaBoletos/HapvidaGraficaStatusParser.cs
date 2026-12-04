using System.Text.Json;

namespace SendDoc.Api.Services.HapvidaBoletos;

internal static class HapvidaGraficaStatusParser
{
    internal static HapvidaGraficaStatusResult Parse(string body, string nuRemessa)
    {
        var result = new HapvidaGraficaStatusResult
        {
            NuRemessa = nuRemessa,
            Pdfs = [],
            Raw = body
        };

        if (string.IsNullOrWhiteSpace(body))
            return result;

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            result.NuRemessa = ReadStr(root, "nuRemessa", "nu_remessa") ?? nuRemessa;

            if (!root.TryGetProperty("pdfs", out var pdfsEl) || pdfsEl.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var pdf in pdfsEl.EnumerateArray())
            {
                var tp = (ReadStr(pdf, "tpEnvio", "tp_envio") ?? "").Trim().ToUpperInvariant();
                var esp = ReadInt(pdf, "tpEspecie", "tp_especie");
                if (tp is not ("E" or "I") || esp is not (53 or 54))
                    continue;

                var fl = (ReadStr(pdf, "flStatus", "fl_status") ?? "P").Trim().ToUpperInvariant();
                if (fl is not ("P" or "V" or "R" or "F")) fl = "P";

                result.Pdfs.Add(new HapvidaGraficaPdfStatus
                {
                    TpEnvio = tp,
                    TpEspecie = esp,
                    FlStatus = fl,
                    NmArquivoPdf = ReadStr(pdf, "nmArquivoPdf", "nm_arquivo_pdf"),
                    DsMotivoRejeicao = ReadStr(pdf, "dsMotivoRejeicao", "ds_motivo_rejeicao"),
                    CdRetornoPdf = ReadNullableInt(pdf, "cdRetornoPdf", "cd_retorno_pdf"),
                    TpEnvioDesc = ReadStr(pdf, "tpEnvioDesc", "tp_envio_desc"),
                    TpEspecieDesc = ReadStr(pdf, "tpEspecieDesc", "tp_especie_desc"),
                    FlStatusDesc = ReadStr(pdf, "flStatusDesc", "fl_status_desc")
                });
            }
        }
        catch
        {
            // mantém lista vazia; Raw preservado para diagnóstico
        }

        return result;
    }

    private static string? ReadStr(JsonElement el, params string[] names)
    {
        foreach (var n in names)
        {
            if (el.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString();
        }
        return null;
    }

    private static int ReadInt(JsonElement el, params string[] names)
    {
        foreach (var n in names)
        {
            if (!el.TryGetProperty(n, out var v)) continue;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
            if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var parsed)) return parsed;
        }
        return 0;
    }

    private static int? ReadNullableInt(JsonElement el, params string[] names)
    {
        var i = ReadInt(el, names);
        return i == 0 ? null : i;
    }
}
