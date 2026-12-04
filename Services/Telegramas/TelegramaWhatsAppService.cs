using Dapper;
using Microsoft.Data.SqlClient;
using SendDoc.Api.Services;
using SendDoc.Api.Services.ComunicadosEspeciaisSequence;

namespace SendDoc.Api.Services.Telegramas;

public sealed class TelegramaWhatsAppService
{
    private readonly string _connectionString;
    private readonly IEvolutionWhatsAppService _evolution;

    public TelegramaWhatsAppService(IConfiguration configuration, IEvolutionWhatsAppService evolution)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection") ?? "";
        _evolution = evolution;
    }

    public async Task SavePhoneAsync(long registroId, string telefone, CancellationToken ct)
    {
        var normalized = ComunicadoEspecialContactSequence.NormalizeBrazilPhone(telefone);
        if (string.IsNullOrWhiteSpace(normalized))
            throw new InvalidOperationException("Telefone WhatsApp invalido.");

        await using var cn = new SqlConnection(_connectionString);
        var affected = await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Telegrama_Registro
   SET Whatsapp1 = @Telefone, UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;",
            new { RegistroId = registroId, Telefone = normalized },
            cancellationToken: ct));
        if (affected == 0)
            throw new InvalidOperationException("Registro nao encontrado.");
    }

    public async Task StartAsync(long registroId, CancellationToken ct)
    {
        await using var cn = new SqlConnection(_connectionString);
        var row = await cn.QueryFirstOrDefaultAsync<RegistroWa>(new CommandDefinition(@"
SELECT RegistroId, Codigo, Whatsapp1, NomeDestinatario
FROM dbo.Telegrama_Registro
WHERE RegistroId = @RegistroId;",
            new { RegistroId = registroId },
            cancellationToken: ct));
        if (row is null)
            throw new InvalidOperationException("Registro nao encontrado.");
        if (string.IsNullOrWhiteSpace(row.Whatsapp1))
            throw new InvalidOperationException("Informe o telefone WhatsApp antes de iniciar.");

        var telefone = ComunicadoEspecialContactSequence.NormalizeBrazilPhone(row.Whatsapp1);
        var body = ComunicadoEspecialWhatsAppConsentSender.BuildConsentMessage(TelegramaWhatsAppInboundService.OperadoraNome);
        var send = await _evolution.SendTextAsync(telefone, body, ct);
        var providerId = !string.IsNullOrWhiteSpace(send.MessageId)
            ? send.MessageId
            : $"evolution:{Guid.NewGuid():N}";

        await cn.ExecuteAsync(new CommandDefinition(@"
UPDATE dbo.Telegrama_Registro
   SET Status = 'WhatsAppPending', LastEventAt = SYSUTCDATETIME(), UpdatedAt = SYSUTCDATETIME()
 WHERE RegistroId = @RegistroId;

IF EXISTS (SELECT 1 FROM dbo.Telegrama_WhatsAppFluxo WHERE RegistroId = @RegistroId)
BEGIN
    UPDATE dbo.Telegrama_WhatsAppFluxo
       SET TelefoneWhatsapp = @Telefone,
           ConsentStatus = 'Pending',
           Step = 'consent_requested',
           LastProviderId = @ProviderId,
           AcceptedAt = NULL,
           RejectedAt = NULL,
           UpdatedAt = SYSUTCDATETIME()
     WHERE RegistroId = @RegistroId;
END
ELSE
BEGIN
    INSERT INTO dbo.Telegrama_WhatsAppFluxo
        (RegistroId, TelefoneWhatsapp, ConsentStatus, Step, LastProviderId, CreatedAt, UpdatedAt)
    VALUES
        (@RegistroId, @Telefone, 'Pending', 'consent_requested', @ProviderId, SYSUTCDATETIME(), SYSUTCDATETIME());
END

INSERT INTO dbo.Telegrama_Evento (RegistroId, EventType, ProviderId, RawJson)
VALUES (@RegistroId, 'whatsapp_consent_requested', @ProviderId, @Raw);",
            new
            {
                RegistroId = registroId,
                Telefone = telefone,
                ProviderId = providerId,
                Raw = send.RawResponse ?? send.Status
            },
            cancellationToken: ct));
    }

    private sealed class RegistroWa
    {
        public long RegistroId { get; set; }
        public string Codigo { get; set; } = "";
        public string? Whatsapp1 { get; set; }
        public string? NomeDestinatario { get; set; }
    }
}
