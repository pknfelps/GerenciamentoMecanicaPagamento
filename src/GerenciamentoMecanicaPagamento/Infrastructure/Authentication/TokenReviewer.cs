using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace GerenciamentoMecanicaPagamento.Infrastructure.Authentication;

internal sealed class TokenReviewer(IHttpClientFactory httpClients, IConfiguration configuration)
{
    internal const string ClientName = "KubernetesTokenReview";
    private const string DefaultCredentialDirectory = "/var/run/secrets/kubernetes.io/serviceaccount";

    public async Task<string?> ReviewAsync(string token, CancellationToken cancellationToken)
    {
        var path = configuration["WorkloadIdentity:ReviewerTokenFile"] ?? DefaultCredentialDirectory + "/token";
        var reviewerToken = (await File.ReadAllTextAsync(path, cancellationToken)).Trim();
        if (reviewerToken.Length == 0 || reviewerToken.Any(char.IsWhiteSpace))
            throw new IOException("Token do revisor indisponível.");

        using var client = httpClients.CreateClient(ClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, "apis/authentication.k8s.io/v1/tokenreviews")
        {
            Content = JsonContent.Create(new
            {
                apiVersion = "authentication.k8s.io/v1",
                kind = "TokenReview",
                spec = new { token, audiences = new[] { WorkloadAuthorization.Audience } }
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", reviewerToken);

        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<ReviewResponse>(cancellationToken);
        var status = result?.Status ?? throw new JsonException("Resposta sem status do TokenReview.");

        return status.Authenticated &&
            status.Audiences?.Contains(WorkloadAuthorization.Audience, StringComparer.Ordinal) == true &&
            status.User?.Username is { } username &&
            username.StartsWith("system:serviceaccount:", StringComparison.Ordinal)
            ? username
            : null;
    }

    internal static HttpClientHandler CreateHandler(IConfiguration configuration)
    {
        var caPath = configuration["WorkloadIdentity:CaFile"] ?? DefaultCredentialDirectory + "/ca.crt";
        return new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (_, certificate, suppliedChain, errors) =>
            {
                if (certificate is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
                    return false;

                var roots = new X509Certificate2Collection();
                roots.ImportFromPemFile(caPath);
                try
                {
                    using var chain = new X509Chain();
                    chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    chain.ChainPolicy.CustomTrustStore.AddRange(roots);
                    if (suppliedChain is not null)
                        foreach (var element in suppliedChain.ChainElements)
                            chain.ChainPolicy.ExtraStore.Add(element.Certificate);
                    chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    chain.ChainPolicy.ApplicationPolicy.Add(new("1.3.6.1.5.5.7.3.1"));
                    return chain.Build(certificate);
                }
                finally
                {
                    foreach (var root in roots)
                        root.Dispose();
                }
            }
        };
    }

    private sealed record ReviewResponse(ReviewStatus? Status);
    private sealed record ReviewStatus(bool Authenticated, string[]? Audiences, ReviewUser? User);
    private sealed record ReviewUser(string? Username);
}
