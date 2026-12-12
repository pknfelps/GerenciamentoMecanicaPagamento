using Amazon.Runtime;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;

namespace GerenciamentoMecanicaPagamento.Infrastructure.Authentication;

internal sealed class MercadoPagoWebhookSignatureDiagnostics(
    IAmazonSecretsManager secrets, ILogger<MercadoPagoWebhookSignatureDiagnostics> logger, string secretId, string orderId)
{
    internal static void Register(IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        if (!environment.IsStaging() ||
            configuration["MercadoPago:WebhookSignatureDiagnosticOrderId"] is not { } orderId ||
            !MercadoPagoWebhookSignature.IsKeyPart(orderId) || !orderId.StartsWith("ORDTST", StringComparison.Ordinal) ||
            configuration["MercadoPago:WebhookSecretId"] is not { Length: > 0 } secretId)
            return;

        services.AddSingleton(provider => new MercadoPagoWebhookSignatureDiagnostics(
            provider.GetRequiredService<IAmazonSecretsManager>(),
            provider.GetRequiredService<ILogger<MercadoPagoWebhookSignatureDiagnostics>>(), secretId, orderId));
    }

    internal async Task CompareAsync(HttpRequest request, MercadoPagoWebhookSignature signature, string currentKey,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(signature.ResourceId, orderId, StringComparison.Ordinal))
            return;

        var lowercase = signature.ResourceId.ToLowerInvariant();
        var externalReferences = request.Query["data.external_reference"];
        var externalReference = externalReferences.Count == 1 ? externalReferences[0] : null;
        var (previousKey, previousKeyStatus) = await ReadPreviousKeyAsync(cancellationToken);

        // Alternative comparisons are diagnostic only. The endpoint still rejects this request.
        logger.LogWarning(
            "Comparação da assinatura do webhook Mercado Pago. Chave anterior: {PreviousKeyStatus}. " +
            "ID original com chave anterior: {PreviousKeyMatches}. ID minúsculo com chave atual ou anterior: " +
            "{CurrentLowercaseMatches}, {PreviousLowercaseMatches}. Referência externa no lugar do ID com " +
            "chave atual ou anterior: {CurrentExternalReferenceMatches}, {PreviousExternalReferenceMatches}.",
            previousKeyStatus, previousKey is not null && signature.Matches(previousKey),
            MatchesAlternate(signature, lowercase, currentKey), MatchesAlternate(signature, lowercase, previousKey),
            MatchesAlternate(signature, externalReference, currentKey), MatchesAlternate(signature, externalReference, previousKey));
    }

    private async Task<(string? Key, string Status)> ReadPreviousKeyAsync(CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var key = await AwsRuntimeSecretStore.ReadAsync(secrets, secretId, budget.Token, "AWSPREVIOUS");
            return string.IsNullOrEmpty(key) ? (null, "Empty") : (key, "Available");
        }
        catch (ResourceNotFoundException)
        {
            return (null, "Missing");
        }
        catch (Exception error) when (error is AmazonServiceException or AmazonClientException or
                                           HttpRequestException or InvalidOperationException or OperationCanceledException)
        {
            return (null, "Unavailable");
        }
    }

    private static bool MatchesAlternate(MercadoPagoWebhookSignature signature, string? id, string? key) =>
        key is not null && MercadoPagoWebhookSignature.IsKeyPart(id) &&
        !string.Equals(id, signature.ResourceId, StringComparison.Ordinal) &&
        (signature with { ResourceId = id! }).Matches(key);
}
