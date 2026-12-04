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
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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

    [TestCase("other-secret")]
    [TestCase("missing-signature")]
    [TestCase("missing-request-id")]
    [TestCase("changed-id-casing")]
    [TestCase("duplicate-timestamp")]
    [TestCase("duplicate-signature")]
    [TestCase("duplicate-query-id")]
    public async Task InvalidSignatureOrAmbiguousSignedFieldsPreventRegistration(string scenario)
    {
        await using var host = await StartAsync();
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

    private async Task<TestHost> StartAsync(string? table = null, TestClock? clock = null)
    {
        clock ??= new TestClock();
        var store = new DynamoDbIntegrationEventStore(Client, table ?? EventsTable, clock);
        var secrets = new StubSecrets();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MercadoPago:WebhookSecretId"] = SecretId,
            ["DynamoDb:Region"] = "us-east-1"
        });
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddSingleton<IIntegrationEventStore>(store);
        builder.Services.AddSingleton<IAmazonSecretsManager>(secrets);
        MercadoPagoWebhookSecret.Register(builder.Services, builder.Configuration);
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
