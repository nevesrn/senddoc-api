using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SendDoc.Api.Services.ComunicadosEspeciaisImport;

internal static class ComunicadosEspeciaisSendGridJsonBuilder
{
    public static JsonObject Create(
        string templateId,
        string codigo,
        string codigoExibicao,
        string emails,
        string nomeRemetente,
        string remetente,
        string subject,
        string html,
        string? htmlPdf = null)
    {
        var to = new JsonArray();
        foreach (var email in SplitEmails(emails))
        {
            to.Add(new JsonObject
            {
                ["email"] = email,
                ["name"] = nomeRemetente
            });
        }

        if (to.Count == 0)
            throw new InvalidOperationException("Nenhum e-mail valido para o codigo " + codigo);

        return new JsonObject
        {
            ["personalizations"] = new JsonArray
            {
                new JsonObject
                {
                    ["to"] = to,
                    ["dynamic_template_data"] = new JsonObject
                    {
                        ["codigo"] = codigoExibicao,
                        ["email"] = emails,
                        ["HTML"] = html,
                        ["HTML_PDF"] = htmlPdf ?? html,
                        ["subject"] = subject
                    },
                    ["subject"] = subject
                }
            },
            ["from"] = new JsonObject
            {
                ["email"] = remetente,
                ["name"] = nomeRemetente
            },
            ["reply_to"] = new JsonObject
            {
                ["email"] = remetente,
                ["name"] = nomeRemetente
            },
            ["custom_args"] = new JsonObject
            {
                ["X_Id_Message"] = codigo
            },
            ["template_id"] = templateId
        };
    }

    public static string BuildJoinJson(string codigo, string tipo, string stampedNotificationJson, string? stampJson)
    {
        var final = new JsonObject
        {
            ["X_Id_Message"] = codigo,
            ["source_base"] = codigo,
            ["destino_azure"] = "COMUNICADOS",
            ["tipo"] = tipo,
            ["notificacao"] = JsonNode.Parse(stampedNotificationJson)?.DeepClone(),
            ["eventos"] = new JsonArray()
        };

        if (!string.IsNullOrWhiteSpace(stampJson))
            final["timestamp"] = JsonNode.Parse(stampJson)?.DeepClone();

        return final.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    public static string StripCarimboPlaceholder(string json) =>
        json.Replace("{{carimbo}}", "", StringComparison.OrdinalIgnoreCase);

    public static byte[] ToUtf8Bytes(string json) => Encoding.UTF8.GetBytes(json);

    private static IEnumerable<string> SplitEmails(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            yield break;

        foreach (var item in value.Split(new[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (item.Contains('@') && item.Contains('.'))
                yield return item;
        }
    }
}
