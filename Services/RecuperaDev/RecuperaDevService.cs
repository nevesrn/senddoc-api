using System.Data;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using SendDoc.Api.Services.ProcessAnalysis;

namespace SendDoc.Api.Services.RecuperaDev;

public interface IRecuperaDevService
{
    Task<RecuperaChangeRequestDto> CreateNovoProcessoAsync(
        string createdBy,
        string generationMode,
        string processName,
        string? description,
        string? baseProcessName,
        string? layoutFileName,
        byte[]? layoutBytes,
        string? sampleFileName,
        byte[]? sampleBytes,
        CancellationToken ct);

    Task<IReadOnlyList<RecuperaChangeRequestDto>> ListAsync(string? createdByFilter, CancellationToken ct);
    Task<RecuperaChangeRequestDetailDto?> GetAsync(Guid requestId, CancellationToken ct);
    Task AddMessageAsync(Guid requestId, string author, string body, bool isSystem, CancellationToken ct);
    Task<bool> RequestPublishBuildAsync(Guid requestId, string requestedBy, CancellationToken ct);
    Task<bool> ApproveDeployAsync(Guid requestId, string approvedBy, CancellationToken ct);
    Task<bool> RetryDeployAsync(Guid requestId, string requestedBy, CancellationToken ct);
    Task<RecuperaDeployStatusDto> VerifyDeployAsync(Guid requestId, CancellationToken ct);
    Task<RecuperaDeploySyncResultDto> SyncDeployIfNeededAsync(Guid requestId, string requestedBy, CancellationToken ct);
    Task<bool> UpdateLayoutAndRetryAsync(
        Guid requestId,
        string requestedBy,
        string layoutFileName,
        byte[] layoutBytes,
        string? sampleFileName,
        byte[]? sampleBytes,
        CancellationToken ct);
    Task<bool> RetryBuildAsync(Guid requestId, string requestedBy, CancellationToken ct);
    Task<bool> ClearHistoryAsync(Guid requestId, string requestedBy, CancellationToken ct);
    Task<RecuperaWorkerJobDto?> ClaimNextJobAsync(CancellationToken ct);
    Task UpdateWorkerStatusAsync(Guid requestId, RecuperaWorkerStatusUpdate update, CancellationToken ct);
}

public sealed class RecuperaDevService : IRecuperaDevService
{
    private readonly string _connectionString;
    private readonly string _storageRoot;
    private readonly string _publishLocalDir;
    private readonly string _publishRemoteDir;
    private readonly IProcessAnalysisService _processAnalysis;

    public RecuperaDevService(IConfiguration configuration, IProcessAnalysisService processAnalysis)
    {
        _processAnalysis = processAnalysis;
        _connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("DefaultConnection nao configurada.");
        _storageRoot = configuration["RecuperaDev:StorageRoot"]
            ?? Path.Combine(Path.GetTempPath(), "RecuperaDevRequests");
        _publishLocalDir = configuration["RecuperaDev:PublishLocalDir"]
            ?? @"C:\ENTRADA\DEPLOY\Deploy RECUPERA";
        _publishRemoteDir = configuration["RecuperaDev:PublishRemoteDir"]
            ?? @"\\192.168.18.115\entrada\PROGRAMAS\SISTEMA\Recupera\RECUPERA";
    }

    public async Task<RecuperaChangeRequestDto> CreateNovoProcessoAsync(
        string createdBy,
        string generationMode,
        string processName,
        string? description,
        string? baseProcessName,
        string? layoutFileName,
        byte[]? layoutBytes,
        string? sampleFileName,
        byte[]? sampleBytes,
        CancellationToken ct)
    {
        processName = NormalizeProcessName(processName);
        if (string.IsNullOrWhiteSpace(processName))
            throw new ArgumentException("Nome do processo obrigatorio.");

        var isManual = generationMode.Equals(RecuperaGenerationModes.Manual, StringComparison.OrdinalIgnoreCase);
        var isDuplicate = generationMode.Equals(RecuperaGenerationModes.Duplicar, StringComparison.OrdinalIgnoreCase);
        var isAssistido = generationMode.Equals(RecuperaGenerationModes.AssistidoIA, StringComparison.OrdinalIgnoreCase);
        var isAlterar = generationMode.Equals(RecuperaGenerationModes.Alterar, StringComparison.OrdinalIgnoreCase);
        var isAuto = !isManual && !isDuplicate && !isAssistido && !isAlterar;
        var requestType = RecuperaGenerationModes.ToRequestType(generationMode);

        baseProcessName = string.IsNullOrWhiteSpace(baseProcessName) ? null : NormalizeProcessName(baseProcessName);

        if (isAlterar)
        {
            if (string.IsNullOrWhiteSpace(description) || description.Trim().Length < 10)
                throw new ArgumentException(
                    "No modo alterar, descreva o que deve mudar no processo existente (minimo 10 caracteres).");

            var catalogKey = baseProcessName ?? processName;
            var alterContext = _processAnalysis.BuildRecuperaAlterContext(catalogKey);
            if (alterContext is null)
                throw new ArgumentException(
                    $"Processo '{catalogKey}' nao encontrado no catalogo Recupera. Use Analise de processos para escolher um existente.");

            processName = alterContext.ProcessName;
            baseProcessName = alterContext.ProcessName;
        }
        else if (isManual || isAssistido)
        {
            if (string.IsNullOrWhiteSpace(description) || description.Trim().Length < 15)
                throw new ArgumentException(
                    isAssistido
                        ? "No modo assistido (IA), descreva o que o processo deve fazer (minimo 15 caracteres)."
                        : "No modo manual, descreva o que o processo deve fazer (minimo 15 caracteres).");
        }
        else if (isDuplicate)
        {
            if (string.IsNullOrWhiteSpace(baseProcessName))
                throw new ArgumentException("No modo duplicar, informe o processo base (menu Recupera existente).");
            if (string.IsNullOrWhiteSpace(description) || description.Trim().Length < 10)
                throw new ArgumentException("Descreva o que muda em relacao ao processo base (minimo 10 caracteres).");
        }
        else
        {
            if (layoutBytes is null || layoutBytes.Length == 0)
                throw new ArgumentException("Arquivo de layout obrigatorio no modo automatico.");
            if (sampleBytes is null || sampleBytes.Length == 0)
                throw new ArgumentException("Arquivo de amostra obrigatorio no modo automatico.");
        }

        string? layoutJson = null;
        RecuperaAlterContextDto? alterSnapshot = null;
        if (isAuto && layoutBytes is not null)
        {
            var layoutText = ReadText(layoutBytes);
            var layout = RecuperaLayoutParser.Parse(layoutText, sampleBytes);
            layoutJson = JsonSerializer.Serialize(layout);
        }
        else if (isManual)
        {
            layoutJson = JsonSerializer.Serialize(new { mode = "manual", processName });
        }
        else if (isAssistido)
        {
            layoutJson = JsonSerializer.Serialize(new
            {
                mode = "assistido",
                processName,
                baseProcessName,
                description = description!.Trim()
            });
        }
        else if (isDuplicate)
        {
            layoutJson = JsonSerializer.Serialize(new
            {
                mode = "duplicate",
                baseProcessName,
                description = description!.Trim()
            });
        }
        else if (isAlterar)
        {
            alterSnapshot = _processAnalysis.BuildRecuperaAlterContext(baseProcessName ?? processName)!;
            layoutJson = JsonSerializer.Serialize(new
            {
                mode = "alterar",
                catalogId = alterSnapshot.CatalogId,
                processName = alterSnapshot.ProcessName,
                className = alterSnapshot.ClassName,
                method = alterSnapshot.Method,
                handlerSource = alterSnapshot.HandlerSource,
                sourceFile = alterSnapshot.SourceFile,
                summary = alterSnapshot.Summary,
                details = alterSnapshot.Details,
                pipelineNote = alterSnapshot.PipelineNote,
                sourceHint = alterSnapshot.SourceHint,
                methodSourceExcerpt = alterSnapshot.MethodSourceExcerpt,
                description = description!.Trim()
            });
        }

        var requestId = Guid.NewGuid();
        var requestDir = Path.Combine(_storageRoot, requestId.ToString("N"));
        Directory.CreateDirectory(requestDir);

        string? layoutPath = null;
        string? samplePath = null;
        string? layoutFileStored = null;
        string? sampleFileStored = null;

        if (layoutBytes is { Length: > 0 } && !string.IsNullOrWhiteSpace(layoutFileName))
        {
            layoutFileStored = SanitizeFileName(layoutFileName);
            layoutPath = Path.Combine(requestDir, layoutFileStored);
            await File.WriteAllBytesAsync(layoutPath, layoutBytes, ct);
        }

        if (sampleBytes is { Length: > 0 } && !string.IsNullOrWhiteSpace(sampleFileName))
        {
            sampleFileStored = SanitizeFileName(sampleFileName);
            samplePath = Path.Combine(requestDir, sampleFileStored);
            await File.WriteAllBytesAsync(samplePath, sampleBytes, ct);
        }

        if (isAlterar && alterSnapshot is not null)
        {
            await File.WriteAllTextAsync(
                Path.Combine(requestDir, "alter-context.json"),
                JsonSerializer.Serialize(alterSnapshot, new JsonSerializerOptions { WriteIndented = true }),
                ct);
        }

        using var cn = new SqlConnection(_connectionString);
        await cn.ExecuteAsync(new CommandDefinition(@"
INSERT INTO dbo.Recupera_ChangeRequest
    (RequestId, CreatedBy, RequestType, ProcessName, BaseProcessName, Description,
     LayoutFileName, LayoutStoragePath, SampleFileName, SampleStoragePath, LayoutJson, Status)
VALUES
    (@RequestId, @CreatedBy, @RequestType, @ProcessName, @BaseProcessName, @Description,
     @LayoutFileName, @LayoutStoragePath, @SampleFileName, @SampleStoragePath, @LayoutJson, @Status)",
            new
            {
                RequestId = requestId,
                CreatedBy = createdBy,
                RequestType = requestType,
                ProcessName = processName,
                BaseProcessName = baseProcessName,
                Description = description,
                LayoutFileName = layoutFileStored,
                LayoutStoragePath = layoutPath,
                SampleFileName = sampleFileStored,
                SampleStoragePath = samplePath,
                LayoutJson = layoutJson,
                Status = RecuperaChangeStatuses.Submitted
            },
            cancellationToken: ct));

        var modeLabel = isAlterar
            ? "alterar processo existente (IA)"
            : isAssistido
            ? "desenvolvimento assistido (IA)"
            : isManual
                ? "desenvolvimento manual"
                : isDuplicate
                    ? "duplicar processo"
                    : "geracao automatica (layout)";
        await AddMessageInternalAsync(cn, requestId, createdBy,
            isAlterar && alterSnapshot is not null
                ? $"Pedido de alteracao ({modeLabel}): '{processName}' — metodo {alterSnapshot.ClassName}.{alterSnapshot.Method}(). Aguardando worker."
                : $"Pedido criado ({modeLabel}): '{processName}'. Aguardando processamento pelo worker.",
            isSystem: true, ct);

        return (await GetInternalAsync(cn, requestId, ct))!;
    }

    public async Task<IReadOnlyList<RecuperaChangeRequestDto>> ListAsync(string? createdByFilter, CancellationToken ct)
    {
        using var cn = new SqlConnection(_connectionString);
        var rows = await cn.QueryAsync<RecuperaChangeRequestDto>(new CommandDefinition(@"
SELECT RequestId, CreatedAt, CreatedBy, RequestType, ProcessName, BaseProcessName, Description,
       LayoutFileName, SampleFileName, Status, ErrorMessage, ApprovedBy, ApprovedAt,
       PublishedAt, DeployedAt, RevisionBefore, RevisionAfter, GeneratedMethodName
FROM dbo.Recupera_ChangeRequest
WHERE (@CreatedBy IS NULL OR CreatedBy = @CreatedBy)
ORDER BY CreatedAt DESC",
            new { CreatedBy = createdByFilter },
            cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<RecuperaChangeRequestDetailDto?> GetAsync(Guid requestId, CancellationToken ct)
    {
        using var cn = new SqlConnection(_connectionString);
        var request = await GetInternalAsync(cn, requestId, ct);
        if (request is null)
            return null;

        var messages = await cn.QueryAsync<RecuperaChangeMessageDto>(new CommandDefinition(@"
SELECT MessageId, RequestId, CreatedAt, Author, Body, IsSystem
FROM dbo.Recupera_ChangeMessage
WHERE RequestId = @RequestId
ORDER BY CreatedAt, MessageId",
            new { RequestId = requestId },
            cancellationToken: ct));

        var buildLog = await cn.QueryFirstOrDefaultAsync<string>(new CommandDefinition(
            "SELECT BuildLog FROM dbo.Recupera_ChangeRequest WHERE RequestId = @RequestId",
            new { RequestId = requestId },
            cancellationToken: ct));

        return new RecuperaChangeRequestDetailDto(request, buildLog, messages.ToList());
    }

    public Task AddMessageAsync(Guid requestId, string author, string body, bool isSystem, CancellationToken ct)
    {
        using var cn = new SqlConnection(_connectionString);
        return AddMessageInternalAsync(cn, requestId, author, body, isSystem, ct);
    }

    public async Task<bool> RequestPublishBuildAsync(Guid requestId, string requestedBy, CancellationToken ct)
    {
        using var cn = new SqlConnection(_connectionString);
        var row = await cn.QueryFirstOrDefaultAsync<(string Status, string RequestType)>(new CommandDefinition(
            "SELECT Status, RequestType FROM dbo.Recupera_ChangeRequest WHERE RequestId = @RequestId",
            new { RequestId = requestId }, cancellationToken: ct));

        if (string.IsNullOrEmpty(row.Status))
            return false;

        if (row.Status is not RecuperaChangeStatuses.AwaitingManualDev)
            throw new InvalidOperationException($"Pedido nao pode publicar build no status '{row.Status}'.");

        if (!string.Equals(row.RequestType, RecuperaRequestTypes.DesenvolvimentoManual, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Publicar build manual so se aplica a pedidos de desenvolvimento manual.");

        await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Recupera_ChangeRequest SET Status = @Status WHERE RequestId = @RequestId",
            new { RequestId = requestId, Status = RecuperaChangeStatuses.ReadyToPublish },
            cancellationToken: ct));

        await AddMessageInternalAsync(cn, requestId, requestedBy,
            "Implementacao manual registrada. O worker publicara o Recupera (ClickOnce) na proxima execucao.",
            isSystem: true, ct);
        return true;
    }

    public async Task<bool> ApproveDeployAsync(Guid requestId, string approvedBy, CancellationToken ct)
    {
        using var cn = new SqlConnection(_connectionString);
        var current = await cn.QueryFirstOrDefaultAsync<string>(new CommandDefinition(
            "SELECT Status FROM dbo.Recupera_ChangeRequest WHERE RequestId = @RequestId",
            new { RequestId = requestId }, cancellationToken: ct));

        if (current is null)
            return false;

        if (current is not RecuperaChangeStatuses.AwaitingApproval)
            throw new InvalidOperationException($"Pedido nao pode ser aprovado no status '{current}'.");

        await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Recupera_ChangeRequest
SET ApprovedBy = @ApprovedBy, ApprovedAt = SYSUTCDATETIME(), Status = @Status
WHERE RequestId = @RequestId",
            new
            {
                RequestId = requestId,
                ApprovedBy = approvedBy,
                Status = RecuperaChangeStatuses.DeployApproved
            },
            cancellationToken: ct));

        await AddMessageInternalAsync(cn, requestId, approvedBy,
            "Deploy aprovado. O worker copiara para o servidor 115 na proxima execucao.",
            isSystem: true, ct);
        return true;
    }

    public async Task<bool> RetryDeployAsync(Guid requestId, string requestedBy, CancellationToken ct)
    {
        using var cn = new SqlConnection(_connectionString);
        var row = await cn.QueryFirstOrDefaultAsync<(string Status, DateTime? ApprovedAt)>(new CommandDefinition(
            "SELECT Status, ApprovedAt FROM dbo.Recupera_ChangeRequest WHERE RequestId = @RequestId",
            new { RequestId = requestId }, cancellationToken: ct));

        if (string.IsNullOrEmpty(row.Status))
            return false;

        var canRetryWithoutApproval = row.Status is RecuperaChangeStatuses.Deployed
            or RecuperaChangeStatuses.AwaitingApproval;

        if (!canRetryWithoutApproval && row.ApprovedAt is null)
            throw new InvalidOperationException("Pedido ainda nao foi aprovado para deploy.");

        if (row.Status is not (
            RecuperaChangeStatuses.Failed
            or RecuperaChangeStatuses.Processing
            or RecuperaChangeStatuses.Deployed
            or RecuperaChangeStatuses.AwaitingApproval))
        {
            throw new InvalidOperationException($"Pedido nao pode recopiar no status '{row.Status}'.");
        }

        await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Recupera_ChangeRequest
SET Status = @Status, ErrorMessage = NULL
WHERE RequestId = @RequestId",
            new { RequestId = requestId, Status = RecuperaChangeStatuses.DeployApproved },
            cancellationToken: ct));

        await AddMessageInternalAsync(cn, requestId, requestedBy,
            "Deploy reenviado para a fila. O worker tentara copiar novamente para o servidor 115.",
            isSystem: true, ct);
        return true;
    }

    public async Task<RecuperaDeployStatusDto> VerifyDeployAsync(Guid requestId, CancellationToken ct)
    {
        using var cn = new SqlConnection(_connectionString);
        var row = await cn.QueryFirstOrDefaultAsync<(int? RevisionAfter, string Status)>(new CommandDefinition(
            "SELECT RevisionAfter, Status FROM dbo.Recupera_ChangeRequest WHERE RequestId = @RequestId",
            new { RequestId = requestId },
            cancellationToken: ct));

        if (string.IsNullOrEmpty(row.Status))
            throw new InvalidOperationException("Pedido nao encontrado.");

        return RecuperaDeployVerifier.Compare(_publishLocalDir, _publishRemoteDir, row.RevisionAfter);
    }

    public async Task<RecuperaDeploySyncResultDto> SyncDeployIfNeededAsync(
        Guid requestId,
        string requestedBy,
        CancellationToken ct)
    {
        var status = await VerifyDeployAsync(requestId, ct);
        if (!status.CanCompare)
        {
            return new RecuperaDeploySyncResultDto(
                Ok: false,
                WasInSync: false,
                DeployQueued: false,
                Status: status);
        }

        if (status.InSync)
        {
            return new RecuperaDeploySyncResultDto(
                Ok: true,
                WasInSync: true,
                DeployQueued: false,
                Status: status);
        }

        var queued = await RetryDeployAsync(requestId, requestedBy, ct);
        return new RecuperaDeploySyncResultDto(
            Ok: queued,
            WasInSync: false,
            DeployQueued: queued,
            Status: status with { Message = "115 desatualizado — copia recolocada na fila do worker." });
    }

    public async Task<bool> UpdateLayoutAndRetryAsync(
        Guid requestId,
        string requestedBy,
        string layoutFileName,
        byte[] layoutBytes,
        string? sampleFileName,
        byte[]? sampleBytes,
        CancellationToken ct)
    {
        if (layoutBytes is null || layoutBytes.Length == 0)
            throw new ArgumentException("Arquivo de layout obrigatorio.");

        using var cn = new SqlConnection(_connectionString);
        var row = await cn.QueryFirstOrDefaultAsync<(string RequestType, string Status, string? SampleStoragePath)>(
            new CommandDefinition(
                "SELECT RequestType, Status, SampleStoragePath FROM dbo.Recupera_ChangeRequest WHERE RequestId = @RequestId",
                new { RequestId = requestId },
                cancellationToken: ct));

        if (string.IsNullOrEmpty(row.Status))
            return false;

        if (!IsAutoLayoutRequestType(row.RequestType))
            throw new InvalidOperationException("Atualizar layout so se aplica a pedidos de geracao automatica (layout).");

        if (row.Status is not (RecuperaChangeStatuses.Failed or RecuperaChangeStatuses.AwaitingApproval))
            throw new InvalidOperationException($"Layout nao pode ser atualizado no status '{row.Status}'.");

        byte[] sampleForParse;
        if (sampleBytes is { Length: > 0 })
        {
            sampleForParse = sampleBytes;
        }
        else if (!string.IsNullOrWhiteSpace(row.SampleStoragePath) && File.Exists(row.SampleStoragePath))
        {
            sampleForParse = await File.ReadAllBytesAsync(row.SampleStoragePath, ct);
        }
        else
        {
            throw new ArgumentException("Envie o arquivo de amostra (.txt) junto com o layout corrigido.");
        }

        var layoutText = ReadText(layoutBytes);
        var layout = RecuperaLayoutParser.Parse(layoutText, sampleForParse);
        var layoutJson = JsonSerializer.Serialize(layout);

        var requestDir = Path.Combine(_storageRoot, requestId.ToString("N"));
        Directory.CreateDirectory(requestDir);

        var layoutStored = SanitizeFileName(layoutFileName);
        var layoutPath = Path.Combine(requestDir, layoutStored);
        await File.WriteAllBytesAsync(layoutPath, layoutBytes, ct);

        string? sampleStored = null;
        string? samplePath = row.SampleStoragePath;
        if (sampleBytes is { Length: > 0 } && !string.IsNullOrWhiteSpace(sampleFileName))
        {
            sampleStored = SanitizeFileName(sampleFileName);
            samplePath = Path.Combine(requestDir, sampleStored);
            await File.WriteAllBytesAsync(samplePath, sampleBytes, ct);
        }

        await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Recupera_ChangeRequest
SET Status = @Status,
    LayoutFileName = @LayoutFileName,
    LayoutStoragePath = @LayoutStoragePath,
    SampleFileName = COALESCE(@SampleFileName, SampleFileName),
    SampleStoragePath = COALESCE(@SampleStoragePath, SampleStoragePath),
    LayoutJson = @LayoutJson,
    ErrorMessage = NULL,
    BuildLog = NULL,
    GeneratedMethodName = NULL,
    ApprovedBy = NULL,
    ApprovedAt = NULL,
    PublishedAt = NULL
WHERE RequestId = @RequestId",
            new
            {
                RequestId = requestId,
                Status = RecuperaChangeStatuses.Submitted,
                LayoutFileName = layoutStored,
                LayoutStoragePath = layoutPath,
                SampleFileName = sampleStored,
                SampleStoragePath = samplePath,
                LayoutJson = layoutJson
            },
            cancellationToken: ct));

        await AddMessageInternalAsync(cn, requestId, requestedBy,
            "Layout atualizado. Pedido recolocado na fila para geracao e publicacao.",
            isSystem: true, ct);
        return true;
    }

    public async Task<bool> RetryBuildAsync(Guid requestId, string requestedBy, CancellationToken ct)
    {
        using var cn = new SqlConnection(_connectionString);
        var row = await cn.QueryFirstOrDefaultAsync<(string RequestType, string Status)>(new CommandDefinition(
            "SELECT RequestType, Status FROM dbo.Recupera_ChangeRequest WHERE RequestId = @RequestId",
            new { RequestId = requestId },
            cancellationToken: ct));

        if (string.IsNullOrEmpty(row.Status))
            return false;

        if (row.Status is not (
            RecuperaChangeStatuses.Failed
            or RecuperaChangeStatuses.Deployed
            or RecuperaChangeStatuses.AwaitingApproval))
        {
            throw new InvalidOperationException($"Pedido nao pode ser reprocessado no status '{row.Status}'.");
        }

        if (row.RequestType is RecuperaRequestTypes.DesenvolvimentoManual)
            throw new InvalidOperationException("Pedidos manuais nao sao reprocessados automaticamente.");

        await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Recupera_ChangeRequest
SET Status = @Status,
    ErrorMessage = NULL,
    BuildLog = NULL,
    ApprovedBy = NULL,
    ApprovedAt = NULL,
    PublishedAt = NULL,
    DeployedAt = NULL
WHERE RequestId = @RequestId",
            new { RequestId = requestId, Status = RecuperaChangeStatuses.Submitted },
            cancellationToken: ct));

        await AddMessageInternalAsync(cn, requestId, requestedBy,
            "Pedido recolocado na fila. O worker tentara gerar/publicar novamente.",
            isSystem: true, ct);
        return true;
    }

    public async Task<bool> ClearHistoryAsync(Guid requestId, string requestedBy, CancellationToken ct)
    {
        using var cn = new SqlConnection(_connectionString);
        var status = await cn.QueryFirstOrDefaultAsync<string>(new CommandDefinition(
            "SELECT Status FROM dbo.Recupera_ChangeRequest WHERE RequestId = @RequestId",
            new { RequestId = requestId },
            cancellationToken: ct));

        if (status is null)
            return false;

        if (status is RecuperaChangeStatuses.Processing)
            throw new InvalidOperationException("Aguarde o processamento terminar antes de limpar o historico.");

        await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Recupera_ChangeRequest
SET ErrorMessage = NULL, BuildLog = NULL
WHERE RequestId = @RequestId",
            new { RequestId = requestId },
            cancellationToken: ct));

        await cn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM dbo.Recupera_ChangeMessage WHERE RequestId = @RequestId",
            new { RequestId = requestId },
            cancellationToken: ct));

        await AddMessageInternalAsync(cn, requestId, requestedBy,
            "Historico de erros e mensagens anteriores foi limpo.",
            isSystem: true, ct);
        return true;
    }

    public async Task<RecuperaWorkerJobDto?> ClaimNextJobAsync(CancellationToken ct)
    {
        using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        using var tx = cn.BeginTransaction(IsolationLevel.ReadCommitted);

        var job = await cn.QueryFirstOrDefaultAsync<RecuperaWorkerJobDto>(new CommandDefinition(@"
SELECT TOP (1)
    RequestId, RequestType, ProcessName, BaseProcessName, Description,
    LayoutStoragePath, SampleStoragePath, LayoutJson, Status,
    CASE
        WHEN Status = @Submitted THEN 'Build'
        WHEN Status = @ReadyToPublish THEN 'Publish'
        ELSE 'Deploy'
    END AS JobAction
FROM dbo.Recupera_ChangeRequest WITH (UPDLOCK, READPAST, ROWLOCK)
WHERE Status IN (@Submitted, @ReadyToPublish, @DeployApproved)
ORDER BY
    CASE Status WHEN @Submitted THEN 0 WHEN @ReadyToPublish THEN 1 ELSE 2 END,
    CreatedAt",
            new
            {
                Submitted = RecuperaChangeStatuses.Submitted,
                ReadyToPublish = RecuperaChangeStatuses.ReadyToPublish,
                DeployApproved = RecuperaChangeStatuses.DeployApproved
            },
            transaction: tx,
            cancellationToken: ct));

        if (job is null)
        {
            tx.Commit();
            return null;
        }

        var jobAction = job.Status switch
        {
            RecuperaChangeStatuses.Submitted => "Build",
            RecuperaChangeStatuses.ReadyToPublish => "Publish",
            _ => "Deploy"
        };

        await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Recupera_ChangeRequest SET Status = @Status WHERE RequestId = @RequestId",
            new { Status = RecuperaChangeStatuses.Processing, job.RequestId },
            transaction: tx,
            cancellationToken: ct));

        tx.Commit();
        return job with { Status = RecuperaChangeStatuses.Processing, JobAction = job.JobAction ?? jobAction };
    }

    public async Task UpdateWorkerStatusAsync(Guid requestId, RecuperaWorkerStatusUpdate update, CancellationToken ct)
    {
        using var cn = new SqlConnection(_connectionString);
        await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Recupera_ChangeRequest
SET Status = @Status,
    BuildLog = COALESCE(@BuildLog, BuildLog),
    ErrorMessage = @ErrorMessage,
    RevisionBefore = COALESCE(@RevisionBefore, RevisionBefore),
    RevisionAfter = COALESCE(@RevisionAfter, RevisionAfter),
    GeneratedMethodName = COALESCE(@GeneratedMethodName, GeneratedMethodName),
    PublishedAt = CASE WHEN @Status = @PublishedStatus THEN SYSUTCDATETIME() ELSE PublishedAt END,
    DeployedAt = CASE WHEN @Status = @DeployedStatus THEN SYSUTCDATETIME() ELSE DeployedAt END
WHERE RequestId = @RequestId",
            new
            {
                RequestId = requestId,
                update.Status,
                update.BuildLog,
                update.ErrorMessage,
                update.RevisionBefore,
                update.RevisionAfter,
                update.GeneratedMethodName,
                PublishedStatus = RecuperaChangeStatuses.Published,
                DeployedStatus = RecuperaChangeStatuses.Deployed
            },
            cancellationToken: ct));

        if (!string.IsNullOrWhiteSpace(update.SystemMessage))
        {
            await AddMessageInternalAsync(cn, requestId, "worker", update.SystemMessage, isSystem: true, ct);
        }

        if (!string.IsNullOrWhiteSpace(update.ChangeSummary))
        {
            await AddMessageInternalAsync(
                cn,
                requestId,
                "worker",
                "O que foi feito:\n\n" + update.ChangeSummary.Trim(),
                isSystem: true,
                ct);
        }
    }

    private static async Task<RecuperaChangeRequestDto?> GetInternalAsync(SqlConnection cn, Guid requestId, CancellationToken ct)
        => await cn.QueryFirstOrDefaultAsync<RecuperaChangeRequestDto>(new CommandDefinition(@"
SELECT RequestId, CreatedAt, CreatedBy, RequestType, ProcessName, BaseProcessName, Description,
       LayoutFileName, SampleFileName, Status, ErrorMessage, ApprovedBy, ApprovedAt,
       PublishedAt, DeployedAt, RevisionBefore, RevisionAfter, GeneratedMethodName
FROM dbo.Recupera_ChangeRequest
WHERE RequestId = @RequestId",
            new { RequestId = requestId },
            cancellationToken: ct));

    private static async Task AddMessageInternalAsync(
        SqlConnection cn,
        Guid requestId,
        string author,
        string body,
        bool isSystem,
        CancellationToken ct)
    {
        await cn.ExecuteAsync(new CommandDefinition(@"
INSERT INTO dbo.Recupera_ChangeMessage (RequestId, Author, Body, IsSystem)
VALUES (@RequestId, @Author, @Body, @IsSystem)",
            new { RequestId = requestId, Author = author, Body = body, IsSystem = isSystem },
            cancellationToken: ct));
    }

    private static string NormalizeProcessName(string name)
        => (name ?? "").Trim().ToUpperInvariant();

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
            sb.Append(invalid.Contains(ch) ? '_' : ch);
        return sb.ToString();
    }

    private static string ReadText(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static bool IsAutoLayoutRequestType(string requestType)
        => string.Equals(requestType, RecuperaRequestTypes.GeracaoLayout, StringComparison.OrdinalIgnoreCase)
           || string.Equals(requestType, RecuperaRequestTypes.NovoProcesso, StringComparison.OrdinalIgnoreCase);
}
