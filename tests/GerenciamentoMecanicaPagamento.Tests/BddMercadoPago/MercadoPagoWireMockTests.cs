using Amazon;
using Amazon.Runtime;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Amazon.SQS;
using Amazon.SQS.Model;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using GerenciamentoMecanicaPagamento.Endpoints;
using GerenciamentoMecanicaPagamento.Infrastructure;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;
using GerenciamentoMecanicaPagamento.Infrastructure.Messaging;
using Mecanica.Bdd;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed class MercadoPagoWireMockTests : DynamoDbLocalTests
{
    [Test]
    public async Task SignedWebhookReconcilesTheSimulatedOrderAndPublishesPaymentConfirmed()
    {
        const string accessToken = "bdd-synthetic-token";
        const string webhookSecret = "bdd-synthetic-webhook-key";
        const string tokenSecretId = "bdd-access-token";
        const string webhookSecretId = "bdd-webhook-signature";
        using var simulator = new MercadoPagoStub(accessToken);
        using var secrets = new TestSecrets(new Dictionary<string, string>
        {
            [tokenSecretId] = accessToken,
            [webhookSecretId] = webhookSecret
        });
        var clock = TimeProvider.System;
        var events = new DynamoDbIntegrationEventStore(Client, EventsTable, clock);
        var quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
        var ledger = new DynamoDbPaymentLedger(Client, quotes, clock,
            new(ChargesTable, OrderChargeStateTable, PaymentsTable, EventsTable, ChargesByOrder));

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Bdd" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MercadoPago:AccessTokenSecretId"] = tokenSecretId,
            ["MercadoPago:ExternalPosId"] = "BDD-POS",
            ["MercadoPago:WebhookSecretId"] = webhookSecretId,
            ["MercadoPago:OrdersBaseUrl"] = simulator.BaseAddress.AbsoluteUri,
            ["DynamoDb:Region"] = "us-east-1"
        });
        builder.Services.AddSingleton(clock);
        builder.Services.AddSingleton<IAmazonSecretsManager>(secrets);
        builder.Services.AddSingleton<IIntegrationEventStore>(events);
        MercadoPagoOrdersClient.Register(builder.Services, builder.Configuration, builder.Environment.IsEnvironment("Bdd"));
        MercadoPagoWebhookSecret.Register(builder.Services, builder.Configuration);

        await using var app = builder.Build();
        app.MapMercadoPagoWebhook();
        await app.StartAsync();
        using var gateway = app.GetTestClient();
        using var scope = app.Services.CreateScope();
        var provider = scope.ServiceProvider.GetRequiredService<IPaymentProvider>();

        var now = clock.GetUtcNow();
        var quote = new Quote(Guid.NewGuid(), 1, Guid.NewGuid(), now,
            [new(QuoteItemType.Service, Guid.NewGuid(), "Reparo", 1, 120m, 120m),
             new(QuoteItemType.Material, Guid.NewGuid(), "Material", 2, 30m, 60m)]);
        Assert.That(await quotes.TryIssueAsync(quote, null, default), Is.True);
        Assert.That(await quotes.TryDecideAsync(quote.Decide(Guid.NewGuid(), QuoteDecisionType.Approve, null, now), default), Is.True);
        var charge = (await ledger.StartChargeAsync(new(quote.OrderId, quote.Version, quote.LockOperationId)))!;
        Assert.That(await ChargeCreation.TryCompleteAsync(charge, provider, ledger, clock, default), Is.True);
        var pending = (await ledger.FindChargeAsync(charge.ChargeId))!;
        Assert.That(pending.Status, Is.EqualTo(ChargeStatus.Pending));
        var resourceId = pending.Provider.ResourceId!;
        var before = await provider.GetAsync(resourceId, default);
        Assert.That((before.Status, before.ExternalReference, before.TotalAmount, before.Currency),
            Is.EqualTo(("created", charge.ChargeId.ToString("D"), 180m, "BRL")));

        var eventId = await simulator.ConfirmAsync(charge.ChargeId, 180m, "BRL", gateway, webhookSecret);
        var eventKey = $"mercado-pago:event:{eventId}";
        Assert.That((await events.FindAsync(eventKey))?.Status, Is.EqualTo(IntegrationEventStatus.Pending));
        Assert.That((await ledger.FindChargeAsync(charge.ChargeId))?.Status, Is.EqualTo(ChargeStatus.Pending));

        var processor = new NotificationProcessor(events, provider, ledger, ledger, new AwaitingPayment(quote), clock);
        await processor.ProcessAsync(eventKey, default);
        Assert.That((await events.FindAsync(eventKey))?.Status, Is.EqualTo(IntegrationEventStatus.Processed));
        var paid = (await ledger.FindChargeAsync(charge.ChargeId))!;
        Assert.That((paid.Status, paid.Provider.ResourceId), Is.EqualTo((ChargeStatus.Paid, resourceId)));
        var payment = (await ledger.FindPaymentAsync(paid.ChargeId, paid.ConfirmedPaymentId!))!;
        Assert.That((payment.Status, payment.Amount, payment.Currency), Is.EqualTo((PaymentStatus.Approved, 180m, "BRL")));

        using var sqs = new TestSqs();
        var publisher = new OutboxPublisher(new DynamoDbOutboxStore(Client, EventsTable, clock), sqs,
            new OutboxDestinations(new Dictionary<string, string> { ["OS"] = "bdd-orders" }),
            NullLogger<OutboxPublisher>.Instance);
        for (var i = 0; i < 5 && await publisher.PublishNextAsync(default); i++)
        {
        }
        var confirmed = sqs.Messages.Single(message => message.GetProperty("message_type").GetString() == "PaymentConfirmed");
        Assert.That(confirmed.GetProperty("order_id").GetGuid(), Is.EqualTo(quote.OrderId));
        Assert.That(confirmed.GetProperty("charge_id").GetGuid(), Is.EqualTo(charge.ChargeId));
        TestContext.Out.WriteLine($"order_id={quote.OrderId:D} charge_id={charge.ChargeId:D} provider_order={resourceId} webhook=200 evento=PaymentConfirmed");
    }

    private sealed class AwaitingPayment(Quote quote) : IOrderPaymentState
    {
        public Task<OrderPaymentState?> ReadPaymentStateAsync(Guid orderId, CancellationToken cancellationToken) =>
            Task.FromResult<OrderPaymentState?>(orderId == quote.OrderId ? new("WaitingForPayment", quote.Version) : null);
    }

    private sealed class TestSecrets(IReadOnlyDictionary<string, string> values)
        : AmazonSecretsManagerClient(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public override Task<GetSecretValueResponse> GetSecretValueAsync(GetSecretValueRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new GetSecretValueResponse { SecretString = values[request.SecretId] });
    }

    private sealed class TestSqs() : AmazonSQSClient(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        internal List<JsonElement> Messages { get; } = [];

        public override Task<GetQueueUrlResponse> GetQueueUrlAsync(GetQueueUrlRequest request,
            CancellationToken cancellationToken = default)
        {
            Assert.That(request.QueueName, Is.EqualTo("bdd-orders"));
            return Task.FromResult(new GetQueueUrlResponse { QueueUrl = "http://sqs.test/bdd-orders" });
        }

        public override Task<SendMessageResponse> SendMessageAsync(SendMessageRequest request,
            CancellationToken cancellationToken = default)
        {
            using var json = JsonDocument.Parse(request.MessageBody);
            Messages.Add(json.RootElement.Clone());
            return Task.FromResult(new SendMessageResponse { MessageId = "bdd-ack" });
        }
    }
}
