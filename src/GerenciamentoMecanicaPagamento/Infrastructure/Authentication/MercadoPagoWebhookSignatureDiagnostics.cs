using System.Security.Cryptography;

namespace GerenciamentoMecanicaPagamento.Infrastructure.Authentication;

internal sealed class MercadoPagoWebhookSignatureDiagnostics(ILogger<MercadoPagoWebhookSignatureDiagnostics> logger)
{
    internal static void Register(IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        if (environment.IsStaging() && configuration.GetValue<bool>("MercadoPago:WebhookSignatureDiagnosticsEnabled"))
            services.AddSingleton<MercadoPagoWebhookSignatureDiagnostics>();
    }

    internal void Log(HttpRequest request, MercadoPagoWebhookSignature signature, bool signatureMatches)
    {
        if (!logger.IsEnabled(LogLevel.Information))
            return;

        var externalReferences = request.Query["data.external_reference"];
        var externalReference = externalReferences.Count == 1 ? externalReferences[0] : null;
        var signatureFingerprint = Convert.ToHexString(SHA256.HashData(signature.Digest));

        logger.LogInformation(
            "Diagnóstico da assinatura do webhook Mercado Pago. DataId: {DataId}. Referência externa: {ExternalReference}. " +
            "Quantidade de referências: {ExternalReferenceCount}. RequestId: {ProviderRequestId}. Timestamp: {SignatureTimestamp}. " +
            "SHA-256 do v1: {SignatureFingerprintSha256}. Assinatura confere: {SignatureMatches}.",
            signature.ResourceId, MercadoPagoWebhookSignature.IsKeyPart(externalReference) ? externalReference : null,
            externalReferences.Count, signature.RequestId, signature.Timestamp, signatureFingerprint, signatureMatches);
    }
}
