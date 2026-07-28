using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SendDoc.Api.Services.ComunicadosEspeciaisSequence;

internal static class ComunicadoEspecialWhatsAppContentHelpers
{
    public static string BuildPrivacyMessage(string? nomeOperadora)
    {
        var operadora = string.IsNullOrWhiteSpace(nomeOperadora) ? "Hapvida" : nomeOperadora.Trim();
        return $@"Protecao e Privacidade dos Seus Dados

A {operadora} reforca seu compromisso com a seguranca e a privacidade das suas informacoes pessoais.

Disponibilizamos nossa Politica de Privacidade, onde voce encontra, de forma clara e transparente, quais dados coletamos durante sua jornada conosco, alem de outras informacoes importantes sobre como tratamos esses dados.

Agradecemos pelo seu aceite!

Conforme informado, seguem as informacoes detalhadas.

Caso necessite de esclarecimentos, utilize os canais de atendimento indicados no material encaminhado.";
    }

    public static string ExtractEmailHtml(byte[] joinJsonBytes) =>
        ExtractTemplateField(joinJsonBytes, "HTML");

    public static string ExtractPdfHtml(byte[] joinJsonBytes)
    {
        var pdfHtml = ExtractTemplateField(joinJsonBytes, "HTML_PDF");
        return !string.IsNullOrWhiteSpace(pdfHtml) ? pdfHtml : ExtractEmailHtml(joinJsonBytes);
    }

    public static bool JoinHasPreparedPdfHtml(byte[] joinJsonBytes) =>
        !string.IsNullOrWhiteSpace(ExtractTemplateField(joinJsonBytes, "HTML_PDF"));

    public static string ExtractTemplateField(byte[] joinJsonBytes, string fieldName)
    {
        try
        {
            using var doc = JsonDocument.Parse(joinJsonBytes);
            var root = doc.RootElement;
            if (!root.TryGetProperty("notificacao", out var notificacao) ||
                !notificacao.TryGetProperty("personalizations", out var personalizations) ||
                personalizations.ValueKind != JsonValueKind.Array ||
                personalizations.GetArrayLength() == 0)
                return string.Empty;

            var first = personalizations[0];
            if (!first.TryGetProperty("dynamic_template_data", out var data))
                return string.Empty;

            if (data.TryGetProperty(fieldName, out var value) && value.ValueKind == JsonValueKind.String)
                return value.GetString() ?? string.Empty;
        }
        catch
        {
            // ignore
        }

        return string.Empty;
    }

    public static string HtmlToWhatsAppText(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return string.Empty;

        var text = html;
        text = Regex.Replace(text, @"<\s*(br|/p|/div|/tr|/table|/h[1-6])\b[^>]*>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<\s*(style|script)\b[^>]*>.*?<\s*/\s*\1\s*>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        text = Regex.Replace(text, @"<[^>]+>", " ");
        text = WebUtility.HtmlDecode(text);
        text = RemoveDiacritics(text);
        text = Regex.Replace(text, @"[ \t]+", " ");
        text = Regex.Replace(text, @"\n\s+", "\n");
        text = Regex.Replace(text, @"\n{3,}", "\n\n");
        return text.Trim();
    }

    public static string LimitWhatsAppText(string text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length <= maxLength)
            return text;

        return text[..Math.Max(0, maxLength - 80)].Trim() + "\n\nMensagem resumida. Consulte a carta em PDF para o conteudo completo.";
    }

    private static string RemoveDiacritics(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return text;

        var normalized = text.Normalize(System.Text.NormalizationForm.FormD);
        var sb = new System.Text.StringBuilder(normalized.Length);
        foreach (var ch in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                sb.Append(ch);
        }

        return sb.ToString().Normalize(System.Text.NormalizationForm.FormC);
    }
}
