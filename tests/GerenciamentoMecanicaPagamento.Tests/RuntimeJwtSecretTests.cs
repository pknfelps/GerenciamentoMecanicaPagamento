using Amazon;
using Amazon.Runtime;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using GerenciamentoMecanicaPagamento.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed class RuntimeJwtSecretTests
{
    private const string SecretId = "/mecanica/hom/base/jwt";
    private const string TestKey = "local-testing-only-key-longer-than-32-characters";

    [Test]
    public async Task ReadsTheSigningKeyFromTheConfiguredSecret()
    {
        using var secrets = new StubSecrets($$"""{"key":"{{TestKey}}"}""");

        var key = await AwsRuntimeSecretStore.ReadJwtSigningKeyAsync(secrets, SecretId, CancellationToken.None);

        Assert.That(key, Is.EqualTo(TestKey));
        Assert.That(secrets.RequestedId, Is.EqualTo(SecretId));
    }

    [TestCase("""{"key":"local-value"}""")]
    [TestCase("""{"invalid":"local-value"}""")]
    [TestCase("local-value")]
    public void RejectsInvalidJwtSecretsWithoutLoggingTheirContent(string value)
    {
        using var secrets = new StubSecrets(value);

        var failure = Assert.ThrowsAsync<InvalidOperationException>(() =>
            AwsRuntimeSecretStore.ReadJwtSigningKeyAsync(secrets, SecretId, CancellationToken.None));

        Assert.That(failure!.ToString(), Does.Not.Contain("local-value"));
    }

    [Test]
    public async Task PreservesLocalJwtConfigurationWhenNoAwsSecretIsConfigured()
    {
        using var configuration = new ConfigurationManager { ["Jwt:Key"] = TestKey };

        await AwsRuntimeSecretStore.ConfigureJwtAsync(configuration);

        Assert.That(configuration["Jwt:Key"], Is.EqualTo(TestKey));
    }

    private sealed class StubSecrets(string payload)
        : AmazonSecretsManagerClient(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public string? RequestedId { get; private set; }

        public override Task<GetSecretValueResponse> GetSecretValueAsync(
            GetSecretValueRequest request, CancellationToken cancellationToken = default)
        {
            RequestedId = request.SecretId;
            return Task.FromResult(new GetSecretValueResponse { SecretString = payload });
        }
    }
}
