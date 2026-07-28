namespace SendDoc.Api.Services;

/// <summary>Contrato minimo para geracao de PDF (SendDoc.Api e Sequence Worker).</summary>
public interface ICertificateComunicadoNovoService
{
    Task<byte[]?> TryGenerateAsync(Stream jsonStream, CancellationToken ct);
    Task<string?> TryGenerateHtmlPdfAsync(string html, string notificacao, CancellationToken ct);
    Task<(byte[]? Pdf, string Diagnostics)> TryGenerateLetterPdfFromJsonBytesAsync(byte[] jsonBytes, string notificacao, CancellationToken ct);
}
