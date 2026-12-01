using Amazon.SQS.Model;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using GerenciamentoMecanicaPagamento.Infrastructure;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;
using GerenciamentoMecanicaPagamento.Infrastructure.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace GerenciamentoMecanicaPagamento.Tests;

[NonParallelizable]
public sealed class GenerateQuoteFlowTests : DynamoDbLocalTests
{
    [Test, Category("AwsEmulator")]
    public async Task GenerateQuoteReadsTheExpectedLockAndPublishesThePersistedQuoteIssuedOnce()
    {
        await using var paymentQueue = await SagaInboxTransport.OpenAsync("pagamento");
        await using var ordersQueue = await SagaInboxTransport.OpenAsync("os");
        var orderId = Guid.NewGuid();
        var lockId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        const int requestedVersion = 1;
        var currentLock = Guid.NewGuid();
        var status = "LOCKED";
        var orderInResponse = orderId;
        var absent = true;
        var serviceId = Guid.NewGuid();
        var materialId = Guid.NewGuid();
        using var reservationHttp = new ReservationEndpoint(orderId, () =>
        {
            if (absent)
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    order_id = orderInResponse, status, lock_operation_id = currentLock,
                    services = new[] { new { service_id = serviceId, description = "Revisão", quantity = 2,
                        hours = 1.25m, price_per_hour = 52.90m } },
                    materials = new[] { new { material_id = materialId, name = "Óleo", brand = "Teste", quantity = 3,
                        unit_price = 13.79m } }
                })
            };
        });

        var tokenFile = Path.GetTempFileName();
        try
        {
            const string firstToken = "payment-catalog-stock-token";
            const string rotatedToken = "rotated-payment-catalog-stock-token";
            await File.WriteAllTextAsync(tokenFile, firstToken);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CatalogStock:BaseUrl"] = "https://catalog-stock.example.test",
                ["CatalogStock:ServiceAccountTokenFile"] = tokenFile
            }).Build();
            var quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
            var receipts = new DynamoDbInbox(Client, EventsTable);
            var clock = TimeProvider.System;
            var ledger = new DynamoDbPaymentLedger(Client, quotes, clock,
                new(ChargesTable, OrderChargeStateTable, PaymentsTable, EventsTable, ChargesByOrder));
            var registrations = new ServiceCollection()
                .AddLogging()
                .AddSingleton<IQuoteStore>(quotes)
                .AddSingleton<IPaymentLedger>(ledger)
                .AddSingleton(receipts)
                .AddSingleton(clock)
                .AddScoped<IInboxHandler, PaymentInboxHandler>();
            CatalogStockHttpReader.Register(registrations, configuration);
            registrations.AddHttpClient(CatalogStockHttpReader.ClientName)
                .ConfigurePrimaryHttpMessageHandler(() => reservationHttp);
            await using var services = registrations.BuildServiceProvider();
            using var inbox = new SqsInbox(paymentQueue.Client, new("local-payment"),
                services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SqsInbox>.Instance);

            string Generate(Guid id) => JsonSerializer.Serialize(new
            {
                message_id = id, message_type = "GenerateQuote", schema_version = 1, order_id = orderId,
                quote_version = requestedVersion, operation_id = lockId
            });

            Task<bool> Poll() => inbox.PollOnceAsync(paymentQueue.QueueUrl, 1, default);
            var issuedKey = IntegrationEventDocument.Key($"outbox#quote#{orderId:D}#{requestedVersion}#issued");

            async Task VerifyPendingAsync()
            {
                Assert.That(await Poll(), Is.True);
                Assert.That(await receipts.ContainsAsync(messageId, default), Is.False);
                Assert.That(await quotes.FindLatestAsync(orderId, default), Is.Null);
                Assert.That((await Client.GetItemAsync(EventsTable, issuedKey, true)).Item, Is.Null.Or.Empty);
            }

            await paymentQueue.SendAsync(Generate(messageId));
            await VerifyPendingAsync();
            absent = false;
            status = "EDITABLE";
            await VerifyPendingAsync();
            status = "LOCKED";
            await VerifyPendingAsync();
            currentLock = lockId;
            orderInResponse = Guid.NewGuid();
            await VerifyPendingAsync();
            orderInResponse = orderId;
            await File.WriteAllTextAsync(tokenFile, rotatedToken);
            Assert.That(await Poll(), Is.True);
            Assert.That(await Poll(), Is.False);

            var quote = (await quotes.FindAsync(orderId, requestedVersion, default))!;
            var pending = (await Client.GetItemAsync(EventsTable, issuedKey, true)).Item;
            var eventId = Guid.Parse(pending["message"].M["message_id"].S);
            Assert.Multiple(() =>
            {
                Assert.That(quote.Status, Is.EqualTo(QuoteStatus.AwaitingDecision));
                Assert.That(quote.LockOperationId, Is.EqualTo(lockId));
                Assert.That(quote.Items.Select(item => item.UnitPrice), Is.EqualTo(new[] { 66.13m, 13.79m }));
                Assert.That(quote.Total, Is.EqualTo(173.63m));
                Assert.That(eventId, Is.Not.EqualTo(messageId));
                Assert.That(pending["status"].S, Is.EqualTo("PENDING"));
                Assert.That(reservationHttp.Tokens, Is.EqualTo(new[] { firstToken, firstToken, firstToken, firstToken, rotatedToken }));
            });
            Assert.That(await receipts.ContainsAsync(messageId, default), Is.True);

            var retryId = Guid.NewGuid();
            foreach (var retry in new[] { messageId, retryId })
            {
                await paymentQueue.SendAsync(Generate(retry));
                Assert.That(await Poll(), Is.True);
                Assert.That(await Poll(), Is.False);
            }
            Assert.That(await receipts.ContainsAsync(retryId, default), Is.True);
            Assert.That(reservationHttp.Tokens, Has.Count.EqualTo(5));
            Assert.That((await quotes.FindLatestAsync(orderId, default))?.IssuedAt, Is.EqualTo(quote.IssuedAt));

            var destination = new Uri(ordersQueue.QueueUrl).Segments[^1];
            var publisher = new OutboxPublisher(new DynamoDbOutboxStore(Client, EventsTable, clock), ordersQueue.Client,
                new(new Dictionary<string, string> { ["OS"] = destination }), NullLogger<OutboxPublisher>.Instance);
            Assert.That(await publisher.PublishNextAsync(default), Is.True);
            Assert.That(await publisher.PublishNextAsync(default), Is.False);
            var deliveries = await ordersQueue.Client.ReceiveMessageAsync(new ReceiveMessageRequest
            {
                QueueUrl = ordersQueue.QueueUrl, WaitTimeSeconds = 2, MaxNumberOfMessages = 1
            });
            var published = deliveries.Messages.Single();
            using var body = JsonDocument.Parse(published.Body);
            var confirmation = body.RootElement;
            Assert.Multiple(() =>
            {
                Assert.That(confirmation.GetProperty("message_type").GetString(), Is.EqualTo("QuoteIssued"));
                Assert.That(confirmation.GetProperty("message_id").GetGuid(), Is.EqualTo(eventId));
                Assert.That(confirmation.GetProperty("order_id").GetGuid(), Is.EqualTo(orderId));
                Assert.That(confirmation.GetProperty("operation_id").GetGuid(), Is.EqualTo(lockId));
                Assert.That(confirmation.GetProperty("quote_version").GetInt32(), Is.EqualTo(requestedVersion));
                Assert.That(confirmation.GetProperty("issued_at").GetDateTimeOffset(), Is.EqualTo(quote.IssuedAt));
            });
            await ordersQueue.Client.DeleteMessageAsync(ordersQueue.QueueUrl, published.ReceiptHandle);
            Assert.That((await Client.GetItemAsync(EventsTable, issuedKey, true)).Item["status"].S, Is.EqualTo("PUBLISHED"));
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    private sealed class ReservationEndpoint(Guid orderId, Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string?> Tokens { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Get));
            Assert.That(request.RequestUri?.AbsoluteUri,
                Is.EqualTo($"https://catalog-stock.example.test/internal/reservations/{orderId:D}"));
            Assert.That(request.Headers.Authorization?.Scheme, Is.EqualTo("Bearer"));
            Tokens.Add(request.Headers.Authorization?.Parameter);
            return Task.FromResult(respond());
        }
    }
}
