using Amazon;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace GerenciamentoMecanicaPagamento.Infrastructure;

internal static class MercadoPagoSecretStore
{
    internal static void Register(IServiceCollection services, IConfiguration configuration)
    {
        var region = configuration["DynamoDb:Region"];
        if (string.IsNullOrWhiteSpace(region))
            throw new InvalidOperationException("Configure DynamoDb:Region para localizar os segredos do Mercado Pago.");

        services.TryAddSingleton<IAmazonSecretsManager>(_ =>
            new AmazonSecretsManagerClient(RegionEndpoint.GetBySystemName(region)));
    }

    internal static async Task<string?> ReadAsync(IAmazonSecretsManager secrets, string secretId,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        var secret = await secrets.GetSecretValueAsync(new GetSecretValueRequest { SecretId = secretId }, budget.Token);
        return secret.SecretString?.Trim();
    }
}

internal sealed class MercadoPagoWebhookSecret(IAmazonSecretsManager secrets, string secretId, TimeProvider clock) : IDisposable
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);
    private readonly SemaphoreSlim refresh = new(1);
    private string? cached;
    private DateTimeOffset expiresAt;

    internal static void Register(IServiceCollection services, IConfiguration configuration)
    {
        if (configuration["MercadoPago:WebhookSecretId"] is not { } secretId || string.IsNullOrWhiteSpace(secretId))
            return;

        MercadoPagoSecretStore.Register(services, configuration);
        services.AddSingleton(provider => new MercadoPagoWebhookSecret(provider.GetRequiredService<IAmazonSecretsManager>(),
            secretId, provider.GetRequiredService<TimeProvider>()));
    }

    internal async Task<string?> ReadAsync(CancellationToken cancellationToken)
    {
        await refresh.WaitAsync(cancellationToken);
        try
        {
            if (cached is not null && clock.GetUtcNow() < expiresAt)
                return cached;

            var value = await MercadoPagoSecretStore.ReadAsync(secrets, secretId, cancellationToken);
            if (string.IsNullOrEmpty(value))
                return null;

            cached = value;
            expiresAt = clock.GetUtcNow().Add(CacheDuration);
            return cached;
        }
        finally
        {
            refresh.Release();
        }
    }

    public void Dispose() => refresh.Dispose();
}
