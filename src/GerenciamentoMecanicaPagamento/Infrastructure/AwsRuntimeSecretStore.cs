using Amazon;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Text.Json;

namespace GerenciamentoMecanicaPagamento.Infrastructure;

internal static class AwsRuntimeSecretStore
{
    internal static void Register(IServiceCollection services, IConfiguration configuration)
    {
        var region = GetRegion(configuration);
        services.TryAddSingleton<IAmazonSecretsManager>(_ => new AmazonSecretsManagerClient(region));
    }

    internal static async Task ConfigureJwtAsync(ConfigurationManager configuration)
    {
        var secretId = configuration["Runtime:JwtSecretId"];
        if (secretId is null)
            return;

        if (string.IsNullOrWhiteSpace(secretId))
            throw new InvalidOperationException("Configure Runtime:JwtSecretId.");

        using var client = new AmazonSecretsManagerClient(GetRegion(configuration));
        configuration["Jwt:Key"] = await ReadJwtSigningKeyAsync(client, secretId, CancellationToken.None);
    }

    internal static async Task<string> ReadJwtSigningKeyAsync(
        IAmazonSecretsManager secrets, string secretId, CancellationToken cancellationToken)
    {
        var value = await ReadAsync(secrets, secretId, cancellationToken);
        try
        {
            using var document = JsonDocument.Parse(value ?? string.Empty);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("key", out var key)
                && key.ValueKind == JsonValueKind.String && key.GetString() is { Length: >= 32 } signingKey
                && !string.IsNullOrWhiteSpace(signingKey))
                return signingKey;
        }
        catch (JsonException)
        {
            // A mensagem de erro não deve incluir dados do Secret.
        }

        throw new InvalidOperationException("The runtime JWT secret does not contain a valid signing key.");
    }

    internal static async Task<string?> ReadAsync(IAmazonSecretsManager secrets, string secretId,
        CancellationToken cancellationToken, string? versionStage = null)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        var secret = await secrets.GetSecretValueAsync(
            new GetSecretValueRequest { SecretId = secretId, VersionStage = versionStage }, budget.Token);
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
