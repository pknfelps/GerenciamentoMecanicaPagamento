using Amazon;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace GerenciamentoMecanicaPagamento.Infrastructure;

internal static class AwsRuntimeSecretStore
{
    internal static void Register(IServiceCollection services, IConfiguration configuration)
    {
        var region = GetRegion(configuration);
        services.TryAddSingleton<IAmazonSecretsManager>(_ => new AmazonSecretsManagerClient(region));
    }

    internal static async Task<string?> ReadAsync(IAmazonSecretsManager secrets, string secretId,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        var secret = await secrets.GetSecretValueAsync(new GetSecretValueRequest { SecretId = secretId }, budget.Token);
        return secret.SecretString?.Trim();
    }

    private static RegionEndpoint GetRegion(IConfiguration configuration)
    {
        var region = configuration["DynamoDb:Region"];
        if (string.IsNullOrWhiteSpace(region))
            throw new InvalidOperationException("Configure DynamoDb:Region para localizar os Secrets de Pagamento.");

        return RegionEndpoint.GetBySystemName(region);
    }
}
