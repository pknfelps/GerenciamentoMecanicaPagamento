using GerenciamentoMecanica.Observability;
using GerenciamentoMecanica.SignalTesting;
using Amazon;
using Amazon.Runtime;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text;
using System.Text.Json;

namespace GerenciamentoMecanicaPagamento.Tests;

[NonParallelizable]
public sealed class MercadoPagoOrdersClientTests
{
    private const string FakeToken = "orders-test-token";
    private const string SecretId = "/mecanica/test/pagamento/mercado-pago-access-token";
    private const string PosId = "TESTPOS01";
    private const string OrderId = "ORDTST123";
    private static readonly Guid ChargeId = Guid.Parse("f488add0-01bf-456e-8feb-7acfd83f82ef");

    [Test, SetCulture("pt-BR")]
    public async Task CreateSendsTheSameChargeIdentityAndDynamicQrRequestOnReplay()
    {
        var bodies = new List<string>();
        using var fixture = new Fixture(async (request, cancellationToken) =>
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            bodies.Add(body);
            using var json = JsonDocument.Parse(body);
            var order = json.RootElement;
            var qr = order.GetProperty("config").GetProperty("qr");
            Assert.Multiple(() =>
            {
                Assert.That(request.Method, Is.EqualTo(HttpMethod.Post));
                Assert.That(request.RequestUri!.AbsoluteUri, Is.EqualTo("https://api.mercadopago.com/v1/orders"));
                Assert.That(request.Headers.Authorization!.Scheme, Is.EqualTo("Bearer"));
                Assert.That(request.Headers.Authorization.Parameter, Is.EqualTo(FakeToken));
                Assert.That(request.Headers.GetValues("X-Idempotency-Key").Single(), Is.EqualTo(ChargeId.ToString("D")));
                Assert.That(order.GetProperty("type").GetString(), Is.EqualTo("qr"));
                Assert.That(order.GetProperty("external_reference").GetString(), Is.EqualTo(ChargeId.ToString("D")));
                Assert.That(order.GetProperty("total_amount").GetString(), Is.EqualTo("125.40"));
                Assert.That(order.TryGetProperty("currency", out _), Is.False);
                Assert.That(qr.GetProperty("external_pos_id").GetString(), Is.EqualTo(PosId));
                Assert.That(qr.GetProperty("mode").GetString(), Is.EqualTo("dynamic"));
                Assert.That(order.GetProperty("transactions").GetProperty("payments").GetArrayLength(), Is.EqualTo(1));
                Assert.That(order.GetProperty("transactions").GetProperty("payments")[0].GetProperty("amount").GetString(),
                    Is.EqualTo("125.40"));
            });
            return Response(HttpStatusCode.Created, OrderJson());
        });

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await fixture.Provider.CreateAsync(new(ChargeId, 125.40m, "BRL"), default);
            Assert.Multiple(() =>
            {
                Assert.That(result.ResourceId, Is.EqualTo(OrderId));
                Assert.That(result.ExternalReference, Is.EqualTo(ChargeId.ToString("D")));
                Assert.That(result.TotalAmount, Is.EqualTo(125.40m));
                Assert.That(result.Status, Is.EqualTo("created"));
                Assert.That(result.Currency, Is.EqualTo("BRL"));
                Assert.That(result.QrData, Is.EqualTo("opaque-test-qr"));
                Assert.That(result.ExpiresAt, Is.EqualTo(DateTimeOffset.Parse("2026-12-03T16:15:00Z")));
                Assert.That(result.Transactions.Single().PaymentId, Is.EqualTo("PAYTST1"));
            });
        }
        Assert.That(bodies[1], Is.EqualTo(bodies[0]));
        Assert.That(fixture.Secrets.RequestedIds, Is.EqualTo(new[] { SecretId, SecretId }));
    }

    [Test]
    public async Task CreateUsesTheCheckoutPersistedForTheOriginalRequest()
    {
        using var fixture = new Fixture(async (request, cancellationToken) =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var pos = json.RootElement.GetProperty("config").GetProperty("qr").GetProperty("external_pos_id").GetString();
            Assert.That(pos, Is.EqualTo("PREVIOUSPOS"));
            return Response(HttpStatusCode.Created, OrderJson());
        });

        var order = await fixture.Provider.CreateAsync(new(ChargeId, 125.40m, "BRL", "PREVIOUSPOS"), default);
        Assert.That(order.ResourceId, Is.EqualTo(OrderId));
    }

    [Test]
    public async Task GetReadsTheOrderAndTheFinancialFieldsFromThePayment()
    {
        var body = $$"""
            {
              "id": "{{OrderId}}", "type": "qr", "external_reference": "{{ChargeId:D}}",
              "status": "processed", "total_amount": "125.40", "currency": "BRL",
              "transactions": {
                "payments": [
                  {
                    "id": "PAYTST2", "status": "processed", "status_detail": "accredited",
                    "amount": "125.40", "paid_amount": "125.40",
                    "payment_method": { "type": "bank_transfer" }
                  }
                ]
              }
            }
            """;
        using var fixture = new Fixture((request, _) =>
        {
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Get));
            Assert.That(request.RequestUri!.AbsoluteUri, Is.EqualTo($"https://api.mercadopago.com/v1/orders/{OrderId}"));
            Assert.That(request.Headers.Authorization?.Parameter, Is.EqualTo(FakeToken));
            Assert.That(request.Headers.Contains("X-Idempotency-Key"), Is.False);
            return Task.FromResult(Response(HttpStatusCode.OK, body));
        });

        var result = await fixture.Provider.GetAsync(OrderId, default);
        Assert.Multiple(() =>
        {
            Assert.That(result.ResourceId, Is.EqualTo(OrderId));
            Assert.That(result.Status, Is.EqualTo("processed"));
            Assert.That(result.TotalAmount, Is.EqualTo(125.40m));
            Assert.That(result.PaidAmount, Is.EqualTo(125.40m));
            Assert.That(result.Currency, Is.EqualTo("BRL"));
            Assert.That(result.Transactions.Single(), Is.EqualTo(
                new ProviderTransaction("PAYTST2", "processed", 125.40m, "BRL", "accredited", "bank_transfer", PaidAmount: 125.40m)));
        });
    }

    [Test]
    public async Task CancelUsesTheOrderIdAndItsOwnIdempotencyKey()
    {
        var expectedKey = $"cancel-{ChargeId:D}";
        var response = OrderJson().Replace("\"created\"", "\"canceled\"");
        using var fixture = new Fixture((request, _) =>
        {
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Post));
            Assert.That(request.RequestUri!.AbsolutePath, Is.EqualTo($"/v1/orders/{OrderId}/cancel"));
            Assert.That(request.Headers.Authorization?.Parameter, Is.EqualTo(FakeToken));
            Assert.That(request.Headers.GetValues("X-Idempotency-Key").Single(), Is.EqualTo(expectedKey));
            Assert.That(request.Content, Is.Null);
            return Task.FromResult(Response(HttpStatusCode.OK, response));
        });

        var result = await fixture.Provider.CancelAsync(OrderId, expectedKey, default);
        Assert.That(result.ResourceId, Is.EqualTo(OrderId));
        Assert.That(result.Status, Is.EqualTo("canceled"));
        Assert.That(result.Transactions.Single().Status, Is.EqualTo("canceled"));
    }

    [Test]
    public async Task GetReturnsQrDataWhenTheOrderIsStillPayable()
    {
        using var fixture = new Fixture((_, _) => Task.FromResult(Response(HttpStatusCode.OK, OrderJson())));
        var order = await fixture.Provider.GetAsync(OrderId, default);
        Assert.That(order.QrData, Is.EqualTo("opaque-test-qr"));
        Assert.That(order.PaidAmount, Is.Null);
    }

    [TestCase(400, true, PaymentProviderFailureKind.Rejected)]
    [TestCase(401, true, PaymentProviderFailureKind.Rejected)]
    [TestCase(404, true, PaymentProviderFailureKind.Rejected)]
    [TestCase(409, true, PaymentProviderFailureKind.Uncertain)]
    [TestCase(408, true, PaymentProviderFailureKind.Uncertain)]
    [TestCase(429, true, PaymentProviderFailureKind.Uncertain)]
    [TestCase(503, true, PaymentProviderFailureKind.Uncertain)]
    [TestCase(404, false, PaymentProviderFailureKind.Temporary)]
    [TestCase(503, false, PaymentProviderFailureKind.Temporary)]
    [TestCase(403, false, PaymentProviderFailureKind.Rejected)]
    public void ClassifiesHttpFailuresWithoutExposingTheResponse(int status, bool create, PaymentProviderFailureKind expected)
    {
        using var signals = new SignalRecording();
        const string rawBody = "<provider-input>private-provider-diagnostic</provider-input>";
        var calls = 0;
        using var fixture = new Fixture((_, _) =>
        {
            calls++;
            return Task.FromResult(Response((HttpStatusCode)status, rawBody));
        });
        var error = Assert.ThrowsAsync<PaymentProviderException>(async () =>
        {
            if (create)
                await fixture.Provider.CreateAsync(new(ChargeId, 125.40m, "BRL"), default);
            else
                await fixture.Provider.GetAsync(OrderId, default);
        })!;

        Assert.Multiple(() =>
        {
            Assert.That(error.Kind, Is.EqualTo(expected));
            Assert.That(error.StatusCode, Is.EqualTo((HttpStatusCode)status));
            Assert.That(error.ToString(), Does.Not.Contain(rawBody).And.Not.Contain(FakeToken));
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(signals.Count(OperationSignals.TechnicalFailures, create ? "mercado_pago.create" : "mercado_pago.read"), Is.EqualTo(1));
            Assert.That(signals.Spans.SelectMany(x => x.TagObjects).Any(x => x.Value?.ToString()?.Contains("private-provider") == true), Is.False);
        });
    }

    [Test]
    public void TimeoutLeavesTheResultOfCreationUncertain()
    {
        using var fixture = new Fixture((_, _) =>
            Task.FromException<HttpResponseMessage>(new TaskCanceledException("upstream timed out")));
        var error = Assert.ThrowsAsync<PaymentProviderException>(async () =>
            await fixture.Provider.CreateAsync(new(ChargeId, 125.40m, "BRL"), default));
        Assert.That(error!.Kind, Is.EqualTo(PaymentProviderFailureKind.Uncertain));
    }

    [Test]
    public void CallerCancellationIsPreserved()
    {
        using var stop = new CancellationTokenSource();
        using var fixture = new Fixture((_, _) =>
        {
            stop.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(stop.Token);
        });
        Assert.That(async () => await fixture.Provider.GetAsync(OrderId, stop.Token),
            Throws.InstanceOf<OperationCanceledException>());
    }

    [TestCase("invalid-json")]
    [TestCase("foreign-currency")]
    [TestCase("wrong-external-reference")]
    [TestCase("wrong-total")]
    [TestCase("missing-qr")]
    public void InconsistentCreationResponseIsUncertain(string scenario)
    {
        var body = scenario switch
        {
            "invalid-json" => "{",
            "foreign-currency" => OrderJson().Replace("\"BRL\"", "\"USD\""),
            "wrong-external-reference" => OrderJson().Replace(ChargeId.ToString("D"), Guid.NewGuid().ToString("D")),
            "wrong-total" => OrderJson().Replace("\"125.40\"", "\"125.41\""),
            _ => OrderJson().Replace("opaque-test-qr", "")
        };
        using var fixture = new Fixture((_, _) => Task.FromResult(Response(HttpStatusCode.Created, body)));
        var error = Assert.ThrowsAsync<PaymentProviderException>(async () =>
            await fixture.Provider.CreateAsync(new(ChargeId, 125.40m, "BRL"), default));
        Assert.That(error!.Kind, Is.EqualTo(PaymentProviderFailureKind.Uncertain));
    }

    [Test]
    public void RejectsAnOrderPathAndAnUnsupportedChargeBeforeRequestingASecret()
    {
        using var fixture = new Fixture((_, _) => throw new AssertionException("Nenhuma chamada HTTP era esperada."));
        var queryError = Assert.ThrowsAsync<PaymentProviderException>(async () =>
            await fixture.Provider.GetAsync("../not-an-order", default))!;
        var createError = Assert.ThrowsAsync<PaymentProviderException>(async () =>
            await fixture.Provider.CreateAsync(new(ChargeId, 125.40m, "USD"), default))!;
        Assert.That(queryError.Kind, Is.EqualTo(PaymentProviderFailureKind.Rejected));
        Assert.That(createError.Kind, Is.EqualTo(PaymentProviderFailureKind.Rejected));
        Assert.That(fixture.Secrets.RequestedIds, Is.Empty);
    }

    [Test]
    public void RejectsAnInvalidSecretWithoutSendingAnHttpRequest()
    {
        using var fixture = new Fixture((_, _) => throw new AssertionException("Nenhuma chamada HTTP era esperada."),
            "{\"access_token\":\"wrong-secret-format\"}");
        var error = Assert.ThrowsAsync<PaymentProviderException>(async () =>
            await fixture.Provider.GetAsync(OrderId, default));
        Assert.That(error!.Kind, Is.EqualTo(PaymentProviderFailureKind.Temporary));
        Assert.That(error.ToString(), Does.Not.Contain("wrong-secret-format"));
    }

    [Test]
    public void RegistersTheProviderOnlyWithTheEnvironmentConfiguration()
    {
        var services = new ServiceCollection();
        MercadoPagoOrdersClient.Register(services, new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();
        Assert.That(provider.GetService<IPaymentProvider>(), Is.Null);

        var incomplete = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MercadoPago:ExternalPosId"] = PosId
        }).Build();
        Assert.Throws<InvalidOperationException>(() => MercadoPagoOrdersClient.Register(new ServiceCollection(), incomplete));
    }

    [TestCase(false, "https://api.mercadopago.com/")]
    [TestCase(true, "http://wiremock:8081/")]
    public void TheSimulatorAddressIsUsedOnlyInBdd(bool bdd, string expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DynamoDb:Region"] = "us-east-1",
            ["MercadoPago:AccessTokenSecretId"] = SecretId,
            ["MercadoPago:ExternalPosId"] = PosId,
            ["MercadoPago:OrdersBaseUrl"] = "http://wiremock:8081/"
        }).Build();
        var registrations = new ServiceCollection();
        MercadoPagoOrdersClient.Register(registrations, configuration, bdd);
        using var services = registrations.BuildServiceProvider();
        using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient(MercadoPagoOrdersClient.ClientName);

        Assert.That(client.BaseAddress, Is.EqualTo(new Uri(expected)));
    }

    private static string OrderJson() => $$"""
        {
          "id": "{{OrderId}}", "type": "qr", "external_reference": "{{ChargeId:D}}",
          "status": "created", "total_amount": "125.40", "currency": "BRL",
          "created_date": "2026-12-03T16:00:00Z", "expiration_time": "PT15M",
          "type_response": { "qr_data": "opaque-test-qr" },
          "transactions": { "payments": [ { "id": "PAYTST1", "status": "created", "amount": "125.40" } ] }
        }
        """;

    private static HttpResponseMessage Response(HttpStatusCode code, string body) => new(code)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    internal sealed class Fixture : IDisposable
    {
        private readonly ServiceProvider services;
        public StubSecretsManager Secrets { get; }
        public IPaymentProvider Provider { get; }

        public Fixture(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, string token = FakeToken)
        {
            Secrets = new StubSecretsManager(token);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DynamoDb:Region"] = "us-east-1",
                ["MercadoPago:AccessTokenSecretId"] = SecretId,
                ["MercadoPago:ExternalPosId"] = PosId
            }).Build();
            var registrations = new ServiceCollection();
            registrations.AddSingleton<IAmazonSecretsManager>(Secrets);
            MercadoPagoOrdersClient.Register(registrations, configuration);
            registrations.AddHttpClient(MercadoPagoOrdersClient.ClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new StubTransport(send));
            services = registrations.BuildServiceProvider();
            Provider = services.GetRequiredService<IPaymentProvider>();
        }

        public void Dispose()
        {
            services.Dispose();
            Secrets.Dispose();
        }
    }

    private sealed class StubTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    internal sealed class StubSecretsManager(string token)
        : AmazonSecretsManagerClient(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public List<string> RequestedIds { get; } = [];

        public override Task<GetSecretValueResponse> GetSecretValueAsync(GetSecretValueRequest request,
            CancellationToken cancellationToken = default)
        {
            RequestedIds.Add(request.SecretId);
            return Task.FromResult(new GetSecretValueResponse { SecretString = token });
        }
    }
}
