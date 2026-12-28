using GerenciamentoMecanica.Authentication;
using GerenciamentoMecanica.GatewayTesting;
using GerenciamentoMecanicaPagamento.Infrastructure.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed class WorkloadAuthorizationTests
{
    [TestCase("GET", "/Orders/id/payment-details", "compositor", HttpStatusCode.OK)]
    [TestCase("GET", "/Orders/id/payment-details", "os", HttpStatusCode.Forbidden)]
    public async Task EvaluatesVerifiedServiceAccountPerOperation(string method, string path, string caller, HttpStatusCode expected)
    {
        // The subject is only used to identify the token type. It is not the verified caller.
        var (status, _) = await RequestAsync(method, path, CreateToken("unverified"), caller);
        Assert.That(status, Is.EqualTo(expected));
    }

    [TestCase("expired", HttpStatusCode.Unauthorized)]
    [TestCase("wrong-audience", HttpStatusCode.Unauthorized)]
    [TestCase("missing-audience", HttpStatusCode.Unauthorized)]
    [TestCase("unauthorized-namespace", HttpStatusCode.Forbidden)]
    [TestCase("unavailable", HttpStatusCode.ServiceUnavailable)]
    [TestCase("invalid-response", HttpStatusCode.ServiceUnavailable)]
    public async Task FailsClosedWhenReviewDoesNotProvePermission(string scenario, HttpStatusCode expected)
    {
        var expiresAt = scenario == "expired" ? DateTimeOffset.UtcNow.AddMinutes(-1) : DateTimeOffset.UtcNow.AddMinutes(5);
        var (status, reviewCount) = await RequestAsync("GET", "/Orders/id/payment-details",
            CreateToken("compositor", expiresAt), "compositor", scenario);
        Assert.That(status, Is.EqualTo(expected));
        Assert.That(reviewCount, Is.EqualTo(1));
    }

    [TestCase(null)]
    [TestCase("invalid-bearer")]
    public async Task RejectsMissingOrMalformedTokenBeforeReview(string? token)
    {
        var (status, reviewCount) = await RequestAsync("GET", "/Orders/id/payment-details", token, "compositor");
        Assert.That(status, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(reviewCount, Is.Zero);
    }

    private static async Task<(HttpStatusCode Status, int Reviews)> RequestAsync(
        string method, string path, string? token, string caller, string scenario = "valid")
    {
        var reviewerTokenFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(reviewerTokenFile, "test-reviewer-token");
            var review = new ReviewEndpoint(token, caller, scenario);
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Configuration["WorkloadIdentity:ReviewerTokenFile"] = reviewerTokenFile;
            builder.Services.AddWorkloadAuthorization();
            builder.Services.AddGatewayUserIdentity();
            builder.Services.AddHttpClient(TokenReviewer.ClientName).ConfigurePrimaryHttpMessageHandler(() => review);
            await using var app = builder.Build();
            app.UseGatewayTestListener();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapMethods("/Orders/id/payment-details", ["GET"], () => "authorized").RequireAuthorization(WorkloadAuthorization.PaymentDetailsRead);
            await app.StartAsync();

            using var client = app.GetTestClient();
            client.BaseAddress = new Uri("https://localhost:8443");
            client.SetGatewayUser("Mechanic", Guid.Parse("d6221a66-8114-4d0b-b088-397b8d0d5393"));
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (token is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request);
            return (response.StatusCode, review.Requests);
        }
        finally
        {
            File.Delete(reviewerTokenFile);
        }
    }

    internal static string CreateToken(string caller, DateTimeOffset? expiresAt = null)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            sub = $"system:serviceaccount:{caller}:{caller}",
            exp = (expiresAt ?? DateTimeOffset.UtcNow.AddMinutes(5)).ToUnixTimeSeconds()
        });
        return $"eyJhbGciOiJSUzI1NiJ9.{WebEncoders.Base64UrlEncode(payload)}.test-signature";
    }

    internal sealed class ReviewEndpoint(string? token, string caller, string scenario) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var root = body.RootElement;
            Assert.Multiple(() =>
            {
                Assert.That(request.Method, Is.EqualTo(HttpMethod.Post));
                Assert.That(request.RequestUri!.AbsoluteUri,
                    Is.EqualTo("https://kubernetes.default.svc/apis/authentication.k8s.io/v1/tokenreviews"));
                Assert.That(request.Headers.Authorization?.ToString(), Is.EqualTo("Bearer test-reviewer-token"));
                Assert.That(root.GetProperty("apiVersion").GetString(), Is.EqualTo("authentication.k8s.io/v1"));
                Assert.That(root.GetProperty("kind").GetString(), Is.EqualTo("TokenReview"));
                Assert.That(root.GetProperty("spec").GetProperty("audiences")[0].GetString(), Is.EqualTo("mecanica:pagamento"));
                Assert.That(root.GetProperty("spec").GetProperty("token").GetString(), Is.EqualTo(token));
            });
            if (scenario == "unavailable")
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            if (scenario == "invalid-response")
                return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("invalid-json") };

            var audiences = scenario switch
            {
                "missing-audience" => null,
                "wrong-audience" => new[] { "mecanica:other" },
                _ => new[] { "mecanica:pagamento" }
            };
            var accountNamespace = scenario == "unauthorized-namespace" ? "other" : caller;
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = JsonContent.Create(new
                {
                    status = new
                    {
                        authenticated = scenario != "expired",
                        audiences,
                        user = new { username = $"system:serviceaccount:{accountNamespace}:{caller}" }
                    }
                })
            };
        }
    }
}
