using System.Text;
using System.Text.Json;

namespace SendDoc.Api.Services.RecuperaDev;

public sealed class RecuperaLayoutDefinition
{
    public string Format { get; set; } = "fixed_width";
    public int? LineLength { get; set; }
    public List<RecuperaLayoutField> Fields { get; set; } = new();
    public string? OutputFolder { get; set; }
    public List<string> GroupBy { get; set; } = new();
}

public sealed class RecuperaLayoutField
{
    public string Name { get; set; } = "";
    public int Start { get; set; }
    public int Length { get; set; }
}

internal static class RecuperaLayoutParser
{
    public static RecuperaLayoutDefinition Parse(string layoutText, byte[]? sampleBytes)
    {
        layoutText = layoutText.Trim();
        RecuperaLayoutDefinition layout;

        if (layoutText.StartsWith('{'))
        {
            layout = JsonSerializer.Deserialize<RecuperaLayoutDefinition>(layoutText, JsonOptions())
                     ?? throw new InvalidOperationException("Layout JSON invalido.");
        }
        else
        {
            layout = ParseSimpleLayout(layoutText);
        }

        if (sampleBytes is { Length: > 0 })
        {
            var sampleLine = ReadFirstNonEmptyLine(sampleBytes);
            if (!layout.LineLength.HasValue && sampleLine.Length > 0)
                layout.LineLength = sampleLine.Length;
        }

        if (layout.Fields.Count == 0)
            throw new InvalidOperationException("Layout sem campos definidos.");

        foreach (var f in layout.Fields)
        {
            if (string.IsNullOrWhiteSpace(f.Name))
                throw new InvalidOperationException("Campo sem nome no layout.");
            if (f.Start < 1 || f.Length < 1)
                throw new InvalidOperationException($"Campo '{f.Name}' com posicao invalida.");
        }

        if (IsSameFolderAsInput(layout.OutputFolder))
            layout.OutputFolder = null;

        return layout;
    }

    internal static bool IsSameFolderAsInput(string? outputFolder)
    {
        if (string.IsNullOrWhiteSpace(outputFolder))
            return true;

        var value = outputFolder.Trim();
        return value.Equals("same", StringComparison.OrdinalIgnoreCase)
               || value.Equals("same_as_input", StringComparison.OrdinalIgnoreCase)
               || value.Equals("input", StringComparison.OrdinalIgnoreCase)
               || value.Equals("origem", StringComparison.OrdinalIgnoreCase)
               || value.Equals("@input", StringComparison.OrdinalIgnoreCase)
               || value.Equals("pasta_origem", StringComparison.OrdinalIgnoreCase);
    }

    private static RecuperaLayoutDefinition ParseSimpleLayout(string text)
    {
        var layout = new RecuperaLayoutDefinition();
        foreach (var rawLine in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.StartsWith('#') || line.StartsWith(';'))
                continue;

            var parts = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2)
                continue;

            var key = parts[0].ToLowerInvariant();
            var value = parts[1];

            if (key is "output" or "outputfolder" or "saida")
            {
                layout.OutputFolder = value;
                continue;
            }

            if (key is "groupby" or "agrupar")
            {
                layout.GroupBy = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                continue;
            }

            if (key is "linelength" or "tamanho_linha")
            {
                if (int.TryParse(value, out var len))
                    layout.LineLength = len;
                continue;
            }

            var segs = value.Split(',', StringSplitOptions.TrimEntries);
            if (segs.Length >= 2
                && int.TryParse(segs[0], out var start)
                && int.TryParse(segs[1], out var length))
            {
                layout.Fields.Add(new RecuperaLayoutField
                {
                    Name = parts[0].Trim(),
                    Start = start,
                    Length = length
                });
            }
        }

        return layout;
    }

    private static string ReadFirstNonEmptyLine(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (reader.ReadLine() is { } line)
        {
            if (!string.IsNullOrWhiteSpace(line))
                return line;
        }

        return "";
    }

    private static JsonSerializerOptions JsonOptions() => new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };
}
