namespace SendDoc.Api.Services.ComunicadosEspeciaisSequence;

/// <summary>
/// Cadencia unificada: Email1(1) → Email2(2) → Email3(3) → Whatsapp1(4) → Whatsapp2(5).
/// Paridade portal (import/release) × NdiSP × ComunicadoEspecialSequenceWorker.
/// </summary>
public static class ComunicadoEspecialContactSequence
{
    public const byte MaxStep = 5;
    public const byte StepEmail1 = 1;
    public const byte StepEmail2 = 2;
    public const byte StepEmail3 = 3;
    public const byte StepWhatsapp1 = 4;
    public const byte StepWhatsapp2 = 5;

    public const string StatusPendingStamp = "PendingStamp";
    public const string StatusWhatsAppReady = "WhatsAppReady";
    public const string SequenceActive = "Active";
    public const string SequenceCompleted = "Completed";
    public const string SequenceExhausted = "Exhausted";

    public static bool IsEmailStep(byte step) => step is >= StepEmail1 and <= StepEmail3;

    public static bool IsWhatsAppStep(byte step) => step is >= StepWhatsapp1 and <= StepWhatsapp2;

    public static string ArchivePlaceholderEmail(string codigo)
        => $"arquivo+{codigo}@noemail.senddoc.local";

    public static bool HasAnyContact(string? email1, string? email2, string? email3, string? whatsapp1, string? whatsapp2)
    {
        foreach (var v in new[] { email1, email2, email3, whatsapp1, whatsapp2 })
        {
            if (!string.IsNullOrWhiteSpace(v))
                return true;
        }

        return false;
    }

    public static byte? GetFirstStep(string? email1, string? email2, string? email3, string? whatsapp1, string? whatsapp2)
    {
        for (byte step = StepEmail1; step <= MaxStep; step++)
        {
            if (!string.IsNullOrWhiteSpace(GetValueAtStep(step, email1, email2, email3, whatsapp1, whatsapp2)))
                return step;
        }

        return null;
    }

    public static byte? GetNextStep(byte currentStep, string? email1, string? email2, string? email3, string? whatsapp1, string? whatsapp2)
    {
        for (byte step = (byte)(currentStep + 1); step <= MaxStep; step++)
        {
            if (!string.IsNullOrWhiteSpace(GetValueAtStep(step, email1, email2, email3, whatsapp1, whatsapp2)))
                return step;
        }

        return null;
    }

    public static string? GetValueAtStep(
        byte step,
        string? email1,
        string? email2,
        string? email3,
        string? whatsapp1,
        string? whatsapp2) => step switch
    {
        StepEmail1 => NormalizeEmail(email1),
        StepEmail2 => NormalizeEmail(email2),
        StepEmail3 => NormalizeEmail(email3),
        StepWhatsapp1 => NormalizePhoneDigits(whatsapp1),
        StepWhatsapp2 => NormalizePhoneDigits(whatsapp2),
        _ => null
    };

    public static string? NormalizeEmail(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    public static string? NormalizePhoneDigits(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var digits = new string(value.Where(char.IsDigit).ToArray());
        return digits.Length >= 10 ? digits : null;
    }

    public static string NormalizeBrazilPhone(string value)
    {
        var digits = new string((value ?? "").Where(char.IsDigit).ToArray());
        if (digits.Length < 10)
            throw new InvalidOperationException($"Telefone deve conter DDD e numero: {value}");
        return digits.StartsWith("55", StringComparison.Ordinal) ? digits : "55" + digits;
    }
}
