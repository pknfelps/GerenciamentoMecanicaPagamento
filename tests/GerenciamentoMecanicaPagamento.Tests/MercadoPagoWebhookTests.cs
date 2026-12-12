using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using GerenciamentoMecanicaPagamento.Endpoints;
using GerenciamentoMecanicaPagamento.Infrastructure;
using GerenciamentoMecanicaPagamento.Infrastructure.Authentication;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed class MercadoPagoWebhookTests : DynamoDbLocalTests
{
    private const string SecretId = "/mecanica/test/pagamento/webhook";
    private const string TestSecret = "synthetic-webhook-signing-key";
    private const string Timestamp = "1742505638683";

    [TestCase(false)]
    [TestCase(true)]
    public async Task RegistersTheFirstNotificationAndAcknowledgesItsRedelivery(bool numericEventId)
    {
        var clock = new TestClock();
        await using var host = await StartAsync(clock: clock);
        var order = OrderId();
        var eventId = Random.Shared.NextInt64(1, long.MaxValue).ToString(CultureInfo.InvariantCulture);
        var payloadId = numericEventId ? (object)long.Parse(eventId, CultureInfo.InvariantCulture) : eventId;
        using var first = Delivery(order, Payload(order, "order.processed", payloadId));
        using var response = await host.Client.SendAsync(first);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var key = $"mercado-pago:event:{eventId}";
        var stored = (await host.Store.FindAsync(key))!;
        Assert.Multiple(() =>
        {
            Assert.That(stored.ProviderEventId, Is.EqualTo(eventId));
            Assert.That(stored.ResourceId, Is.EqualTo(order));
            Assert.That(stored.Action, Is.EqualTo("order.processed"));
            Assert.That(stored.Status, Is.EqualTo(IntegrationEventStatus.Pending));
            Assert.That(stored.ReceivedAt, Is.EqualTo(clock.GetUtcNow()));
            Assert.That(stored.AttemptCount, Is.Zero);
        });

        clock.Advance(TimeSpan.FromMinutes(1));
        using var replay = Delivery(order, Payload(order, "order.processed", payloadId));
        using var replayResponse = await host.Client.SendAsync(replay);
        Assert.That(replayResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await host.Store.FindAsync(key), Is.EqualTo(stored));
        Assert.That(await host.Store.FindDueAsync(20), Does.Contain(key));
        Assert.That(host.Secrets.RequestedIds, Is.EqualTo(new[] { SecretId }));
    }

    [TestCase("23.50", true)]
    [TestCase("23.49", false)]
    public async Task SignedNoticePublishesConfirmationOnlyAfterCheckingTheProviderOrder(string paidAmount, bool shouldSettle)
    {
        var clock = new TestClock();
        await using var host = await StartAsync(clock: clock);
        var order = OrderId();
        var eventId = Guid.NewGuid().ToString("N");
        var eventKey = $"mercado-pago:event:{eventId}";
        var now = clock.GetUtcNow();
        var quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
        var quote = new Quote(Guid.NewGuid(), 1, Guid.NewGuid(), now,
            [new(QuoteItemType.Service, Guid.NewGuid(), "Reparo", 1, 23.50m, 23.50m)]);
        Assert.That(await quotes.TryIssueAsync(quote, null, default), Is.True);
        Assert.That(await quotes.TryDecideAsync(quote.Decide(Guid.NewGuid(), QuoteDecisionType.Approve, null, now), default),
            Is.True);
        var ledger = new DynamoDbPaymentLedger(Client, quotes, clock,
            new(ChargesTable, OrderChargeStateTable, PaymentsTable, EventsTable, ChargesByOrder));
        var charge = (await ledger.StartChargeAsync(new(quote.OrderId, quote.Version, quote.LockOperationId)))!;
        await ledger.RecordChargeOutcomeAsync(charge.ChargeId, new(ChargeStatus.Pending, order, "synthetic-qr"));
        var outboxKey = $"outbox#charge#{charge.ChargeId:D}#payment-confirmed";
        const string providerPaymentId = "TEST-PAYMENT";

        async Task<Dictionary<string, AttributeValue>> ReadConfirmationAsync() =>
            (await Client.GetItemAsync(EventsTable, IntegrationEventDocument.Key(outboxKey), true)).Item ?? [];

        using var delivery = Delivery(order, Payload(order, "order.processed", eventId));
        using var response = await host.Client.SendAsync(delivery);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await host.Store.FindAsync(eventKey))?.Status, Is.EqualTo(IntegrationEventStatus.Pending));
        Assert.That((await ledger.FindChargeAsync(charge.ChargeId))?.Status, Is.EqualTo(ChargeStatus.Pending));
        Assert.That(await ledger.FindPaymentAsync(charge.ChargeId, providerPaymentId), Is.Null);
        Assert.That(await ReadConfirmationAsync(), Is.Empty);

        var providerCalls = 0;
        using var provider = new MercadoPagoOrdersClientTests.Fixture((request, _) =>
        {
            providerCalls++;
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Get));
            Assert.That(request.RequestUri!.AbsolutePath, Is.EqualTo($"/v1/orders/{order}"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    id = order,
                    external_reference = charge.ChargeId.ToString("D"),
                    type = "qr",
                    status = "processed",
                    currency = "BRL",
                    total_amount = "23.50",
                    total_paid_amount = paidAmount,
                    transactions = new
                    {
                        payments = new[]
                        {
                            new
                            {
                                id = providerPaymentId, status = "processed", status_detail = "accredited",
                                amount = "23.50", paid_amount = paidAmount, currency = "BRL"
                            }
                        }
                    }
                })
            });
        });
        var processor = new NotificationProcessor(host.Store, provider.Provider, ledger, ledger,
            new AwaitingPaymentOrder(quote.OrderId, quote.Version), clock);
        await processor.ProcessAsync(eventKey, default);

        var recorded = (await host.Store.FindAsync(eventKey))!;
        var storedCharge = (await ledger.FindChargeAsync(charge.ChargeId))!;
        var payment = (await ledger.FindPaymentAsync(charge.ChargeId, providerPaymentId))!;
        var confirmation = await ReadConfirmationAsync();
        Assert.Multiple(() =>
        {
            Assert.That(recorded.Status, Is.EqualTo(shouldSettle ? IntegrationEventStatus.Processed : IntegrationEventStatus.Failed));
            Assert.That(recorded.LastErrorCode, Is.EqualTo(shouldSettle ? null : "amount_or_currency_mismatch"));
            Assert.That(storedCharge.Status, Is.EqualTo(shouldSettle ? ChargeStatus.Paid : ChargeStatus.Pending));
            Assert.That(storedCharge.ConfirmedPaymentId, Is.EqualTo(shouldSettle ? providerPaymentId : null));
            Assert.That(payment.Status, Is.EqualTo(shouldSettle ? PaymentStatus.Approved : PaymentStatus.ReviewRequired));
        });
        if (shouldSettle)
        {
            var message = confirmation["message"].M;
            Assert.That(message["message_type"].S, Is.EqualTo("PaymentConfirmed"));
            Assert.That(message["charge_id"].S, Is.EqualTo(charge.ChargeId.ToString("D")));
        }
        else
        {
            Assert.That(confirmation, Is.Empty);
        }

        clock.Advance(TimeSpan.FromMinutes(1));
        using var retry = Delivery(order, Payload(order, "order.processed", eventId));
        using var retryResponse = await host.Client.SendAsync(retry);
        Assert.That(retryResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await processor.ProcessAsync(eventKey, default);

        Assert.That(providerCalls, Is.EqualTo(1));
        Assert.That(await host.Store.FindAsync(eventKey), Is.EqualTo(recorded));
        Assert.That(await ledger.FindPaymentAsync(charge.ChargeId, providerPaymentId), Is.EqualTo(payment));
        Assert.That((await ReadConfirmationAsync()).GetValueOrDefault("message_id")?.S,
            Is.EqualTo(confirmation.GetValueOrDefault("message_id")?.S));
    }

    [Test]
    public async Task AnOrderWithoutEventIdUsesOrderActionAndVersion()
    {
        await using var host = await StartAsync();
        var order = OrderId();
        foreach (var action in new[] { "order.processed", "order.expired" })
        {
            using var request = Delivery(order, Payload(order, action, version: 2));
            using var response = await host.Client.SendAsync(request);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            var notification = await host.Store.FindAsync($"mercado-pago:order:{order}:{action}:2");
            Assert.That(notification?.Action, Is.EqualTo(action));
            Assert.That(notification?.ProviderEventId, Is.Null);
        }

        using var incomplete = Delivery(order, Payload(order, "order.processed"));
        using var rejected = await host.Client.SendAsync(incomplete);
        Assert.That(rejected.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await host.Store.FindDueAsync(20), Does.Not.Contain($"mercado-pago:order:{order}:order.processed:"));
    }

    [TestCase("other-secret", "SignatureMismatch", true, true)]
    [TestCase("missing-signature", "InvalidSignatureHeader", false, true)]
    [TestCase("missing-request-id", "InvalidRequestIdHeader", true, false)]
    [TestCase("changed-id-casing", "SignatureMismatch", true, true)]
    [TestCase("duplicate-timestamp", "InvalidSignatureFormat", true, true)]
    [TestCase("duplicate-signature", "InvalidSignatureFormat", true, true)]
    [TestCase("duplicate-query-id", "InvalidDataId", true, true)]
    public async Task InvalidSignatureOrAmbiguousSignedFieldsPreventRegistration(string scenario, string reason,
        bool signaturePresent, bool requestIdPresent)
    {
        var logs = new WebhookLogs();
        await using var host = await StartAsync(logs: logs);
        var order = OrderId();
        var eventId = Guid.NewGuid().ToString("N");
        using var request = Delivery(order, Payload(order, "order.processed", eventId),
            scenario == "other-secret" ? "another-fake-key" : TestSecret);
        switch (scenario)
        {
            case "missing-signature":
                request.Headers.Remove("x-signature");
                break;
            case "missing-request-id":
                request.Headers.Remove("x-request-id");
                break;
            case "changed-id-casing":
                request.RequestUri = new($"/webhooks/mercado-pago?data.id={order.ToLowerInvariant()}", UriKind.Relative);
                break;
            case "duplicate-timestamp":
            case "duplicate-signature":
                var signature = request.Headers.GetValues("x-signature").Single();
                request.Headers.Remove("x-signature");
                var repeated = scenario == "duplicate-timestamp" ? $"ts={Timestamp}" : signature.Split(',').Last();
                request.Headers.TryAddWithoutValidation("x-signature", $"{signature},{repeated}");
                break;
            case "duplicate-query-id":
                request.RequestUri = new($"/webhooks/mercado-pago?data.id={order}&data.id={order}", UriKind.Relative);
                break;
        }

        using var response = await host.Client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(await host.Store.FindAsync($"mercado-pago:event:{eventId}"), Is.Null);
        var warning = logs.Entries.Single();
        Assert.Multiple(() =>
        {
            Assert.That(warning.Keys, Is.EquivalentTo(new[] { "Reason", "SignaturePresent", "RequestIdPresent", "{OriginalFormat}" }));
            Assert.That(warning["Reason"], Is.EqualTo(reason));
            Assert.That(warning["SignaturePresent"], Is.EqualTo(signaturePresent));
            Assert.That(warning["RequestIdPresent"], Is.EqualTo(requestIdPresent));
        });
    }

    [TestCase("Staging", true, true, true)]
    [TestCase("Staging", true, false, true)]
    [TestCase("Staging", false, false, false)]
    [TestCase("Production", true, false, false)]
    public async Task SignatureDiagnosticsRecordOnlyVerificationInputsAndFingerprintInEnabledStaging(
        string environmentName, bool diagnosticsEnabled, bool validSignature, bool expectedLog)
    {
        var logs = new WebhookLogs();
        await using var host = await StartAsync(logs: logs, diagnosticsEnabled: diagnosticsEnabled,
            environmentName: environmentName);
        var order = OrderId();
        var externalReference = Guid.NewGuid().ToString("D");
        var eventId = Guid.NewGuid().ToString("N");
        using var message = Delivery(order, Payload(order, "order.processed", eventId),
            validSignature ? TestSecret : "another-fake-key");
        message.RequestUri = new($"/webhooks/mercado-pago?data.id={order}&type=order&data.external_reference={externalReference}",
            UriKind.Relative);
        var requestId = message.Headers.GetValues("x-request-id").Single();
        var signatureHex = message.Headers.GetValues("x-signature").Single().Split(",v1=")[1];
        var expectedFingerprint = Convert.ToHexString(SHA256.HashData(Convert.FromHexString(signatureHex)));

        using var response = await host.Client.SendAsync(message);

        Assert.That(response.StatusCode, Is.EqualTo(validSignature ? HttpStatusCode.OK : HttpStatusCode.Unauthorized));
        var registered = await host.Store.FindAsync($"mercado-pago:event:{eventId}");
        Assert.That(registered is not null, Is.EqualTo(validSignature));
        var diagnostics = logs.Entries.Where(entry => entry.ContainsKey("SignatureFingerprintSha256")).ToArray();
        if (!expectedLog)
        {
            Assert.That(diagnostics, Is.Empty);
            return;
        }

        var diagnostic = diagnostics.Single();
        Assert.Multiple(() =>
        {
            Assert.That(diagnostic.Keys, Is.EquivalentTo(new[]
            {
                "DataId", "ExternalReference", "ExternalReferenceCount", "ProviderRequestId", "SignatureTimestamp",
                "SignatureFingerprintSha256", "SignatureMatches", "{OriginalFormat}"
            }));
            Assert.That(diagnostic["DataId"], Is.EqualTo(order));
            Assert.That(diagnostic["ExternalReference"], Is.EqualTo(externalReference));
            Assert.That(diagnostic["ExternalReferenceCount"], Is.EqualTo(1));
            Assert.That(diagnostic["ProviderRequestId"], Is.EqualTo(requestId));
            Assert.That(diagnostic["SignatureTimestamp"], Is.EqualTo(Timestamp));
            Assert.That(diagnostic["SignatureFingerprintSha256"], Is.EqualTo(expectedFingerprint));
            Assert.That(diagnostic["SignatureMatches"], Is.EqualTo(validSignature));
        });
    }

    [Test]
    public async Task BodyOrderMustMatchTheSignedQueryAndExistingEventKeepsItsIdentity()
    {
        await using var host = await StartAsync();
        var order = OrderId();
        var eventId = Guid.NewGuid().ToString("N");
        using var mismatch = Delivery(order, Payload(OrderId(), "order.processed", eventId));
        using var mismatchResponse = await host.Client.SendAsync(mismatch);
        Assert.That(mismatchResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await host.Store.FindAsync($"mercado-pago:event:{eventId}"), Is.Null);

        using var valid = Delivery(order, Payload(order, "order.processed", eventId));
        using var validResponse = await host.Client.SendAsync(valid);
        Assert.That(validResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var conflict = Delivery(order, Payload(order, "order.expired", eventId));
        using var conflictResponse = await host.Client.SendAsync(conflict);
        Assert.That(conflictResponse.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That((await host.Store.FindAsync($"mercado-pago:event:{eventId}"))?.Action, Is.EqualTo("order.processed"));
    }

    [Test]
    public async Task ReturnsAnErrorUntilDynamoDbCanRegisterTheOriginalEvent()
    {
        var table = $"{EventsTable}-{Guid.NewGuid():N}";
        await using var host = await StartAsync(table: table);
        var order = OrderId();
        var eventId = Guid.NewGuid().ToString("N");
        using var first = Delivery(order, Payload(order, "order.processed", eventId));
        using var failed = await host.Client.SendAsync(first);
        Assert.That(failed.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));

        await Client.CreateTableAsync(new CreateTableRequest
        {
            TableName = table,
            BillingMode = BillingMode.PAY_PER_REQUEST,
            AttributeDefinitions = [new("event_key", ScalarAttributeType.S)],
            KeySchema = [new("event_key", KeyType.HASH)]
        });
        using var redelivery = Delivery(order, Payload(order, "order.processed", eventId));
        using var recovered = await host.Client.SendAsync(redelivery);
        Assert.That(recovered.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await host.Store.FindAsync($"mercado-pago:event:{eventId}"))?.Status, Is.EqualTo(IntegrationEventStatus.Pending));
    }

    [Test]
    public async Task ReturnsAnErrorWhenTheSigningSecretCannotBeRead()
    {
        await using var host = await StartAsync();
        host.Secrets.Available = false;
        var eventId = Guid.NewGuid().ToString("N");
        var order = OrderId();
        using var request = Delivery(order, Payload(order, "order.processed", eventId));

        using var response = await host.Client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That(await host.Store.FindAsync($"mercado-pago:event:{eventId}"), Is.Null);
    }

    [Test]
    public async Task ReloadsTheSigningSecretAfterItsCacheExpires()
    {
        var clock = new TestClock();
        await using var host = await StartAsync(clock: clock);
        var order = OrderId();
        using var original = Delivery(order, Payload(order, "order.processed", Guid.NewGuid().ToString("N")));
        using var originalResponse = await host.Client.SendAsync(original);
        Assert.That(originalResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        host.Secrets.Value = "synthetic-rotated-webhook-key";
        clock.Advance(TimeSpan.FromMinutes(5));
        using var rotated = Delivery(order, Payload(order, "order.expired", Guid.NewGuid().ToString("N")), host.Secrets.Value);
        using var rotatedResponse = await host.Client.SendAsync(rotated);
        Assert.That(rotatedResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(host.Secrets.RequestedIds, Is.EqualTo(new[] { SecretId, SecretId }));
    }

    private async Task<TestHost> StartAsync(string? table = null, TestClock? clock = null, WebhookLogs? logs = null,
        bool diagnosticsEnabled = false, string? environmentName = null)
    {
        clock ??= new TestClock();
        var store = new DynamoDbIntegrationEventStore(Client, table ?? EventsTable, clock);
        var secrets = new StubSecrets();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = environmentName
        });
        builder.WebHost.UseTestServer();
        if (logs is not null)
            builder.Logging.AddProvider(logs);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MercadoPago:WebhookSecretId"] = SecretId,
            ["MercadoPago:WebhookSignatureDiagnosticsEnabled"] = diagnosticsEnabled ? "true" : "false",
            ["DynamoDb:Region"] = "us-east-1"
        });
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddSingleton<IIntegrationEventStore>(store);
        builder.Services.AddSingleton<IAmazonSecretsManager>(secrets);
        MercadoPagoWebhookSecret.Register(builder.Services, builder.Configuration);
        MercadoPagoWebhookSignatureDiagnostics.Register(builder.Services, builder.Configuration, builder.Environment);
        var app = builder.Build();
        app.MapMercadoPagoWebhook();
        await app.StartAsync();
        return new(app, app.GetTestClient(), store, secrets);
    }

    private static string OrderId() => $"ORD{Guid.NewGuid():N}".ToUpperInvariant();

    private static JsonContent Payload(string order, string action, object? eventId = null, int? version = null) =>
        JsonContent.Create(new { type = "order", action, id = eventId, data = new { id = order, version, status = "processed" } });

    private static HttpRequestMessage Delivery(string order, HttpContent body, string key = TestSecret)
    {
        var requestId = Guid.NewGuid().ToString("D");
        var manifest = Encoding.UTF8.GetBytes($"id:{order};request-id:{requestId};ts:{Timestamp};");
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(key));
        var signature = Convert.ToHexString(hmac.ComputeHash(manifest)).ToLowerInvariant();
        var request = new HttpRequestMessage(HttpMethod.Post, $"/webhooks/mercado-pago?data.id={order}&type=order") { Content = body };
        request.Headers.Add("x-request-id", requestId);
        request.Headers.TryAddWithoutValidation("x-signature", $"ts={Timestamp},v1={signature}");
        return request;
    }

    private sealed class TestHost(WebApplication app, HttpClient client, IIntegrationEventStore store, StubSecrets secrets)
        : IAsyncDisposable
    {
        public HttpClient Client { get; } = client;
        public IIntegrationEventStore Store { get; } = store;
        public StubSecrets Secrets { get; } = secrets;

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync();
            Secrets.Dispose();
        }
    }

    private sealed class WebhookLogs : ILoggerProvider, ILogger
    {
        public List<Dictionary<string, object?>> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) =>
            categoryName == nameof(MercadoPagoWebhookEndpoints) ||
            categoryName == typeof(MercadoPagoWebhookSignatureDiagnostics).FullName
                ? this : NullLogger.Instance;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel is LogLevel.Information or LogLevel.Warning;
        public void Dispose() { }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel) && state is IEnumerable<KeyValuePair<string, object?>> fields)
                Entries.Add(fields.ToDictionary(field => field.Key, field => field.Value));
        }
    }

    private sealed class AwaitingPaymentOrder(Guid expectedOrder, int quoteVersion) : IOrderPaymentState
    {
        public Task<OrderPaymentState?> ReadPaymentStateAsync(Guid orderId, CancellationToken cancellationToken)
        {
            Assert.That(orderId, Is.EqualTo(expectedOrder));
            return Task.FromResult<OrderPaymentState?>(new("WaitingForPayment", quoteVersion));
        }
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan elapsed) => now += elapsed;
    }

    private sealed class StubSecrets : AmazonSecretsManagerClient
    {
        public StubSecrets() : base(new AnonymousAWSCredentials(), RegionEndpoint.USEast1) { }
        public List<string> RequestedIds { get; } = [];
        public bool Available { get; set; } = true;
        public string Value { get; set; } = TestSecret;

        public override Task<GetSecretValueResponse> GetSecretValueAsync(GetSecretValueRequest request,
            CancellationToken cancellationToken = default)
        {
            RequestedIds.Add(request.SecretId);
            return Available
                ? Task.FromResult(new GetSecretValueResponse { SecretString = Value })
                : Task.FromException<GetSecretValueResponse>(new AmazonSecretsManagerException("Indisponibilidade simulada."));
        }
    }
}
