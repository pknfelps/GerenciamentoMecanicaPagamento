using Amazon.SecretsManager;

namespace GerenciamentoMecanicaPagamento.Infrastructure;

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

        AwsRuntimeSecretStore.Register(services, configuration);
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

            var value = await AwsRuntimeSecretStore.ReadAsync(secrets, secretId, cancellationToken);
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
