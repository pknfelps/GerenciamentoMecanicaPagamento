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
            var quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
            var receipts = new DynamoDbInbox(Client, EventsTable);
            var clock = TimeProvider.System;
            await using var services = CreateConsumerServices(quotes, receipts, clock, tokenFile, reservationHttp);
            using var inbox = new SqsInbox(paymentQueue.Client, new("local-payment"),
                services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SqsInbox>.Instance);

            Task<bool> Poll() => inbox.PollOnceAsync(paymentQueue.QueueUrl, 1, default);
            var issuedKey = IntegrationEventDocument.Key($"outbox#quote#{orderId:D}#{requestedVersion}#issued");

            async Task VerifyPendingAsync()
            {
                Assert.That(await Poll(), Is.True);
                Assert.That(await receipts.ContainsAsync(messageId, default), Is.False);
                Assert.That(await quotes.FindLatestAsync(orderId, default), Is.Null);
                Assert.That((await Client.GetItemAsync(EventsTable, issuedKey, true)).Item, Is.Null.Or.Empty);
            }

            await paymentQueue.SendAsync(GenerateQuote(messageId, orderId, requestedVersion, lockId));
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
                Assert.That(quote.Items.Select(item => item.ResourceId), Is.EqualTo(new[] { serviceId, materialId }));
                Assert.That(quote.Items.Select(item => item.Quantity), Is.EqualTo(new[] { 2, 3 }));
                Assert.That(quote.Items.Select(item => item.UnitPrice), Is.EqualTo(new[] { 66.13m, 13.79m }));
                Assert.That(quote.Total, Is.EqualTo(173.63m));
                Assert.That(eventId, Is.Not.EqualTo(messageId));
                Assert.That(pending["status"].S, Is.EqualTo("PENDING"));
                Assert.That(reservationHttp.Tokens, Is.EqualTo(new[] { firstToken, firstToken, firstToken, firstToken, rotatedToken }));
            });
            Assert.That(await receipts.ContainsAsync(messageId, default), Is.True);

            status = "RELEASED";
            currentLock = Guid.NewGuid();
            var retryId = Guid.NewGuid();
            foreach (var retry in new[] { messageId, retryId })
            {
                await paymentQueue.SendAsync(GenerateQuote(retry, orderId, requestedVersion, lockId));
                Assert.That(await Poll(), Is.True);
                Assert.That(await Poll(), Is.False);
            }
            Assert.That(await receipts.ContainsAsync(retryId, default), Is.True);
            Assert.That(reservationHttp.Tokens, Has.Count.EqualTo(5));
            var replayed = (await quotes.FindAsync(orderId, requestedVersion, default))!;
            Assert.That(replayed.IssuedAt, Is.EqualTo(quote.IssuedAt));
            Assert.That(replayed.Items, Is.EqualTo(quote.Items));
            Assert.That((await quotes.FindLatestAsync(orderId, default))?.Version, Is.EqualTo(requestedVersion));

            var confirmation = await PublishAsync(ordersQueue, "OS", clock);
            AssertConfirmation(confirmation, eventId, orderId, requestedVersion, lockId, quote.IssuedAt);
            Assert.That((await Client.GetItemAsync(EventsTable, issuedKey, true)).Item["status"].S, Is.EqualTo("PUBLISHED"));
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Test, Category("AwsEmulator")]
    public async Task RedriveIssuesTheServiceOnlyQuoteWithTheOriginalReservationOperation()
    {
        await using var paymentQueue = await SagaInboxTransport.OpenAsync("pagamento");
        await using var ordersQueue = await SagaInboxTransport.OpenAsync("os");
        var orderId = Guid.NewGuid();
        var lockId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var serviceId = Guid.NewGuid();
        const int version = 1;
        var unavailable = true;
        using var reservationHttp = new ReservationEndpoint(orderId, () => unavailable
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    order_id = orderId, status = "LOCKED", lock_operation_id = lockId,
                    services = new[] { new { service_id = serviceId, description = "Diagnóstico", quantity = 2,
                        hours = 1.5m, price_per_hour = 44.50m } },
                    materials = Array.Empty<object>()
                })
            });
        var tokenFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tokenFile, "payment-catalog-stock-token");
            var quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
            var receipts = new DynamoDbInbox(Client, EventsTable);
            var clock = TimeProvider.System;
            await using var services = CreateConsumerServices(quotes, receipts, clock, tokenFile, reservationHttp);
            using var inbox = new SqsInbox(paymentQueue.Client, new("local-payment"),
                services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SqsInbox>.Instance);

            var original = GenerateQuote(messageId, orderId, version, lockId);
            var issuedKey = IntegrationEventDocument.Key($"outbox#quote#{orderId:D}#{version}#issued");
            await paymentQueue.SendAsync(original);
            for (var attempt = 1; attempt <= 5; attempt++)
            {
                Assert.That(await inbox.PollOnceAsync(paymentQueue.QueueUrl, 1, default), Is.True);
                Assert.That(reservationHttp.Tokens, Has.Count.EqualTo(attempt));
                Assert.That(await receipts.ContainsAsync(messageId, default), Is.False);
                Assert.That(await quotes.FindAsync(orderId, version, default), Is.Null);
                Assert.That((await Client.GetItemAsync(EventsTable, issuedKey, true)).Item, Is.Null.Or.Empty);
            }

            Assert.That(await inbox.PollOnceAsync(paymentQueue.QueueUrl, 1, default), Is.False);
            unavailable = false;
            await paymentQueue.RedriveAsync(original);
            TestContext.Out.WriteLine($"GenerateQuote {messageId:D} da OS {orderId:D}, versão {version}, operação {lockId:D} recuperado da DLQ.");
            Assert.That(await inbox.PollOnceAsync(paymentQueue.QueueUrl, 1, default), Is.True);
            Assert.That(await inbox.PollOnceAsync(paymentQueue.QueueUrl, 1, default), Is.False);
            Assert.That(await receipts.ContainsAsync(messageId, default), Is.True);
            Assert.That(reservationHttp.Tokens, Has.Count.EqualTo(6));

            var quote = (await quotes.FindAsync(orderId, version, default))!;
            var item = quote.Items.Single();
            Assert.Multiple(() =>
            {
                Assert.That(quote.LockOperationId, Is.EqualTo(lockId));
                Assert.That(quote.Currency, Is.EqualTo("BRL"));
                Assert.That(quote.Status, Is.EqualTo(QuoteStatus.AwaitingDecision));
                Assert.That(item.Type, Is.EqualTo(QuoteItemType.Service));
                Assert.That(item.ResourceId, Is.EqualTo(serviceId));
                Assert.That(item.Quantity, Is.EqualTo(2));
                Assert.That(item.UnitPrice, Is.EqualTo(66.75m));
                Assert.That(quote.Total, Is.EqualTo(133.50m));
            });

            var issued = (await Client.GetItemAsync(EventsTable, issuedKey, true)).Item;
            var eventId = Guid.Parse(issued["message"].M["message_id"].S);
            await paymentQueue.SendAsync(original);
            Assert.That(await inbox.PollOnceAsync(paymentQueue.QueueUrl, 1, default), Is.True);
            Assert.That(await inbox.PollOnceAsync(paymentQueue.QueueUrl, 1, default), Is.False);
            Assert.That(reservationHttp.Tokens, Has.Count.EqualTo(6));

            var confirmation = await PublishAsync(ordersQueue, "OS", clock);
            AssertConfirmation(confirmation, eventId, orderId, version, lockId, quote.IssuedAt);
            Assert.That((await Client.GetItemAsync(EventsTable, issuedKey, true)).Item["status"].S, Is.EqualTo("PUBLISHED"));
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Test, Category("AwsEmulator")]
    public async Task ClosingAnInfeasibleIssuancePublishesOneCompensationAndAcknowledgesRedeliveries()
    {
        await using var paymentQueue = await SagaInboxTransport.OpenAsync("pagamento");
        await using var catalogQueue = await SagaInboxTransport.OpenAsync("catalogo-estoque");
        var orderId = Guid.NewGuid();
        var lockId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        const int version = 1;
        using var reservationHttp = new ReservationEndpoint(orderId, () => new HttpResponseMessage(HttpStatusCode.NotFound));
        var tokenFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tokenFile, "payment-catalog-stock-token");
            var quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
            var receipts = new DynamoDbInbox(Client, EventsTable);
            var clock = TimeProvider.System;
            await using var services = CreateConsumerServices(quotes, receipts, clock, tokenFile, reservationHttp);
            using var inbox = new SqsInbox(paymentQueue.Client, new("local-payment"),
                services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SqsInbox>.Instance);

            Task<bool> Poll() => inbox.PollOnceAsync(paymentQueue.QueueUrl, 1, default);
            var original = GenerateQuote(messageId, orderId, version, lockId);
            await paymentQueue.SendAsync(original);
            Assert.That(await Poll(), Is.True);
            Assert.That(await receipts.ContainsAsync(messageId, default), Is.False);
            Assert.That(reservationHttp.Tokens, Has.Count.EqualTo(1));

            string[] command = ["--compensate-quote", orderId.ToString("D"), lockId.ToString("D")];
            var recovery = await Task.WhenAll(QuoteCompensationCommand.RunAsync(command, services),
                QuoteCompensationCommand.RunAsync(command, services));
            Assert.That(recovery, Is.EqualTo(new[] { 0, 0 }));
            var closed = (await quotes.TryCloseIssueAsync(orderId, lockId, clock.GetUtcNow(), default))!;
            Assert.That(closed.Request, Is.EqualTo(new IssueQuoteRequest(orderId, version, lockId)));

            Assert.That(await Poll(), Is.True);
            Assert.That(await Poll(), Is.False);
            Assert.That(await receipts.ContainsAsync(messageId, default), Is.True);
            var replayId = Guid.NewGuid();
            await paymentQueue.SendAsync(GenerateQuote(replayId, orderId, version, lockId));
            Assert.That(await Poll(), Is.True);
            Assert.That(await receipts.ContainsAsync(replayId, default), Is.True);
            Assert.That(reservationHttp.Tokens, Has.Count.EqualTo(1));
            Assert.That(await quotes.FindLatestAsync(orderId, default), Is.Null);

            var delivered = await PublishAsync(catalogQueue, "CATALOG_STOCK", clock);
            Assert.Multiple(() =>
            {
                Assert.That(delivered.GetProperty("message_type").GetString(), Is.EqualTo("CompensateQuote"));
                Assert.That(delivered.GetProperty("schema_version").GetInt32(), Is.EqualTo(1));
                Assert.That(delivered.GetProperty("message_id").GetGuid(), Is.EqualTo(closed.MessageId));
                Assert.That(delivered.GetProperty("order_id").GetGuid(), Is.EqualTo(orderId));
                Assert.That(delivered.GetProperty("quote_version").GetInt32(), Is.EqualTo(version));
                Assert.That(delivered.GetProperty("lock_operation_id").GetGuid(), Is.EqualTo(lockId));
                Assert.That(delivered.GetProperty("closed_at").GetDateTimeOffset(), Is.LessThanOrEqualTo(clock.GetUtcNow()));
            });
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    private ServiceProvider CreateConsumerServices(DynamoDbQuoteStore quotes, DynamoDbInbox receipts,
        TimeProvider clock, string tokenFile, ReservationEndpoint reservationHttp)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CatalogStock:BaseUrl"] = "https://catalog-stock.example.test",
            ["CatalogStock:ServiceAccountTokenFile"] = tokenFile
        }).Build();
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
        return registrations.BuildServiceProvider();
    }

    private async Task<JsonElement> PublishAsync(SagaInboxTransport queue, string target, TimeProvider clock)
    {
        var destination = new Uri(queue.QueueUrl).Segments[^1];
        var publisher = new OutboxPublisher(new DynamoDbOutboxStore(Client, EventsTable, clock), queue.Client,
            new(new Dictionary<string, string> { [target] = destination }), NullLogger<OutboxPublisher>.Instance);
        Assert.That(await publisher.PublishNextAsync(default), Is.True);
        Assert.That(await publisher.PublishNextAsync(default), Is.False);
        var deliveries = await queue.Client.ReceiveMessageAsync(new ReceiveMessageRequest
        {
            QueueUrl = queue.QueueUrl, WaitTimeSeconds = 2, MaxNumberOfMessages = 1
        });
        var published = deliveries.Messages.Single();
        using var body = JsonDocument.Parse(published.Body);
        await queue.Client.DeleteMessageAsync(queue.QueueUrl, published.ReceiptHandle);
        return body.RootElement.Clone();
    }

    private static void AssertConfirmation(JsonElement confirmation, Guid eventId, Guid orderId, int version,
        Guid lockId, DateTimeOffset issuedAt)
    {
        Assert.Multiple(() =>
        {
            Assert.That(confirmation.GetProperty("message_type").GetString(), Is.EqualTo("QuoteIssued"));
            Assert.That(confirmation.GetProperty("message_id").GetGuid(), Is.EqualTo(eventId));
            Assert.That(confirmation.GetProperty("order_id").GetGuid(), Is.EqualTo(orderId));
            Assert.That(confirmation.GetProperty("operation_id").GetGuid(), Is.EqualTo(lockId));
            Assert.That(confirmation.GetProperty("quote_version").GetInt32(), Is.EqualTo(version));
            Assert.That(confirmation.GetProperty("issued_at").GetDateTimeOffset(), Is.EqualTo(issuedAt));
        });
    }

    private static string GenerateQuote(Guid messageId, Guid orderId, int version, Guid lockId) => JsonSerializer.Serialize(new
    {
        message_id = messageId, message_type = "GenerateQuote", schema_version = 1, order_id = orderId,
        quote_version = version, operation_id = lockId
    });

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
