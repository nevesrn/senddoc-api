namespace SendDoc.Api.Services.RecuperaDev;

public sealed record RecuperaChangeRequestDto(
    Guid RequestId,
    DateTime CreatedAt,
    string CreatedBy,
    string RequestType,
    string ProcessName,
    string? BaseProcessName,
    string? Description,
    string? LayoutFileName,
    string? SampleFileName,
    string Status,
    string? ErrorMessage,
    string? ApprovedBy,
    DateTime? ApprovedAt,
    DateTime? PublishedAt,
    DateTime? DeployedAt,
    int? RevisionBefore,
    int? RevisionAfter,
    string? GeneratedMethodName);

public sealed record RecuperaChangeMessageDto(
    long MessageId,
    Guid RequestId,
    DateTime CreatedAt,
    string Author,
    string Body,
    bool IsSystem);

public sealed record RecuperaChangeRequestDetailDto(
    RecuperaChangeRequestDto Request,
    string? BuildLog,
    IReadOnlyList<RecuperaChangeMessageDto> Messages);

public sealed record RecuperaWorkerJobDto(
    Guid RequestId,
    string RequestType,
    string ProcessName,
    string? BaseProcessName,
    string? Description,
    string? LayoutStoragePath,
    string? SampleStoragePath,
    string? LayoutJson,
    string Status,
    string JobAction);

public sealed record RecuperaWorkerStatusUpdate(
    string Status,
    string? BuildLog,
    string? ErrorMessage,
    int? RevisionBefore,
    int? RevisionAfter,
    string? GeneratedMethodName,
    string? SystemMessage,
    string? ChangeSummary);

public static class RecuperaChangeStatuses
{
    public const string Submitted = "Submitted";
    public const string Processing = "Processing";
    public const string AwaitingManualDev = "AwaitingManualDev";
    public const string ReadyToPublish = "ReadyToPublish";
    public const string AwaitingApproval = "AwaitingApproval";
    public const string DeployApproved = "DeployApproved";
    public const string Published = "Published";
    public const string Deployed = "Deployed";
    public const string Failed = "Failed";
}

public static class RecuperaRequestTypes
{
    /// <summary>Gera codigo a partir de layout + amostra (texto posicional).</summary>
    public const string GeracaoLayout = "GeracaoLayout";

    /// <summary>Legado — equivalente a GeracaoLayout.</summary>
    public const string NovoProcesso = "NovoProcesso";

    /// <summary>Implementacao manual no VB; descricao e a especificacao.</summary>
    public const string DesenvolvimentoManual = "DesenvolvimentoManual";

    /// <summary>Copia processo existente (Form1 ou gerado) e aplica alteracoes da descricao.</summary>
    public const string DuplicarProcesso = "DuplicarProcesso";

    /// <summary>Agente Cursor SDK edita VB conforme especificacao; worker publica e faz deploy.</summary>
    public const string DesenvolvimentoAssistido = "DesenvolvimentoAssistido";

    /// <summary>Agente Cursor SDK altera processo existente in-place (mesmo nome no menu).</summary>
    public const string AlterarProcesso = "AlterarProcesso";
}

public static class RecuperaGenerationModes
{
    public const string AutoLayout = "auto";
    public const string Manual = "manual";
    public const string Duplicar = "duplicar";
    public const string AssistidoIA = "ia";
    public const string Alterar = "alterar";

    public static string ToRequestType(string mode)
    {
        if (mode.Equals(Manual, StringComparison.OrdinalIgnoreCase))
            return RecuperaRequestTypes.DesenvolvimentoManual;
        if (mode.Equals(Duplicar, StringComparison.OrdinalIgnoreCase))
            return RecuperaRequestTypes.DuplicarProcesso;
        if (mode.Equals(AssistidoIA, StringComparison.OrdinalIgnoreCase))
            return RecuperaRequestTypes.DesenvolvimentoAssistido;
        if (mode.Equals(Alterar, StringComparison.OrdinalIgnoreCase))
            return RecuperaRequestTypes.AlterarProcesso;
        return RecuperaRequestTypes.GeracaoLayout;
    }
}
