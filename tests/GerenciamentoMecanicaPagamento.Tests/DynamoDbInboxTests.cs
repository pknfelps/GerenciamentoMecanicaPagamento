using Amazon.DynamoDBv2;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;
using GerenciamentoMecanicaPagamento.Infrastructure.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;

namespace GerenciamentoMecanicaPagamento.Tests;

[NonParallelizable]
public sealed class DynamoDbInboxTests : DynamoDbLocalTests
{
    [Test]
    public async Task AReceiptConflictRollsBackTheQuoteAndChargeWrites()
    {
        var quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
        var clock = TimeProvider.System;
        var ledger = Ledger(quotes, clock);
        var order = Guid.NewGuid();
        var operation = Guid.NewGuid();
        var receipt = Guid.NewGuid();
        var key = IntegrationEventDocument.Key($"inbox#{receipt:D}");
        await Client.PutItemAsync(EventsTable, key);
        var quote = new Quote(order, 1, operation, clock.GetUtcNow(),
            [new(QuoteItemType.Material, Guid.NewGuid(), "Óleo", 1, 12m, 12m)]);

        Assert.That(await quotes.TryIssueAsync(quote, null, default, receipt), Is.False);
        Assert.That(await quotes.FindLatestAsync(order, default), Is.Null);
        var outboxKey = IntegrationEventDocument.Key($"outbox#quote#{order:D}#1#issued");
        Assert.That((await Client.GetItemAsync(EventsTable, outboxKey, true)).Item, Is.Null.Or.Empty);
        Assert.That(await quotes.TryIssueAsync(quote, null, default), Is.True);
        Assert.That(await quotes.TryDecideAsync(quote.Decide(Guid.NewGuid(), QuoteDecisionType.Approve, null, clock.GetUtcNow()),
            default), Is.True);
        var request = new StartChargeRequest(order, 1, operation) { MessageId = receipt };
        Assert.ThrowsAsync<InvalidOperationException>(async () => await ledger.StartChargeAsync(request));
        Assert.That(await ledger.FindCurrentChargeAsync(order), Is.Null);
        Assert.That(await ledger.ListChargesAsync(order), Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    [Category("AwsEmulator")]
    public async Task InboxChecksTheApprovedReservationAndReplaysAnExpiredCharge(bool servicesOnly)
    {
        await using var transport = await SagaInboxTransport.OpenAsync("pagamento");
        var reader = new ReservationReader();
        var quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
        var clock = TimeProvider.System;
        var ledger = Ledger(quotes, clock);
        var receipts = new DynamoDbInbox(Client, EventsTable);
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IReservationReader>(reader)
            .AddSingleton<IQuoteStore>(quotes)
            .AddSingleton<IPaymentLedger>(ledger)
            .AddSingleton(receipts)
            .AddSingleton(clock)
            .AddScoped<IInboxHandler, PaymentInboxHandler>()
            .BuildServiceProvider();
        using var inbox = new SqsInbox(transport.Client, new("local-payment"),
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SqsInbox>.Instance);
        var order = Guid.NewGuid();
        var operation = Guid.NewGuid();
        var issueId = Guid.NewGuid();
        var completionId = Guid.NewGuid();

        string Issue(Guid id) => JsonSerializer.Serialize(new
        {
            message_id = id, message_type = "GenerateQuote", schema_version = 1,
            order_id = order, quote_version = 2, operation_id = operation
        });

        string Complete(Guid id, int version, Guid? lockId = null) => JsonSerializer.Serialize(new
        {
            message_id = id, message_type = "ReservationCompleted", schema_version = 1,
            order_id = order, quote_version = version, lock_operation_id = lockId ?? operation
        });

        Task<bool> Poll() => inbox.PollOnceAsync(transport.QueueUrl, 1, default);
        await transport.SendAsync(Issue(issueId));
        Assert.That(await Poll(), Is.True);
        Assert.That(await receipts.ContainsAsync(issueId, default), Is.False);
        Assert.That(await quotes.FindLatestAsync(order, default), Is.Null);
        reader.Reservation = servicesOnly
            ? new(order, ReservationStatus.Locked, operation, [new(Guid.NewGuid(), "Mão de obra", 1, 1.5m, 8m)], [])
            : new(order, ReservationStatus.Locked, operation, [], [new(Guid.NewGuid(), "Óleo", 1, 12m)]);
        Assert.That(await Poll(), Is.True);
        Assert.That(await Poll(), Is.False);
        Assert.That(await receipts.ContainsAsync(issueId, default), Is.True);
        Assert.That(reader.Reads, Is.EqualTo(2));
        var quote = await quotes.FindLatestAsync(order, default);
        Assert.That(quote?.Status, Is.EqualTo(QuoteStatus.AwaitingDecision));

        var wrongLock = Guid.NewGuid();
        await transport.SendAsync(Complete(wrongLock, 2, Guid.NewGuid()));
        Assert.That(await Poll(), Is.True);
        Assert.That(await Poll(), Is.False);
        Assert.That(await receipts.ContainsAsync(wrongLock, default), Is.True);
        Assert.That(await ledger.FindCurrentChargeAsync(order), Is.Null);

        var completion = Complete(completionId, 2);
        await transport.SendAsync(completion);
        Assert.That(await Poll(), Is.True);
        Assert.That(await receipts.ContainsAsync(completionId, default), Is.False);
        Assert.That(await ledger.FindCurrentChargeAsync(order), Is.Null);
        Assert.That(await quotes.TryDecideAsync(quote!.Decide(Guid.NewGuid(), QuoteDecisionType.Approve, null,
            clock.GetUtcNow()), default), Is.True);
        Assert.That(await Poll(), Is.True);
        Assert.That(await Poll(), Is.False);
        Assert.That(await receipts.ContainsAsync(completionId, default), Is.True);
        var charge = await ledger.FindCurrentChargeAsync(order);
        Assert.That(charge, Is.Not.Null);
        Assert.That((charge!.Status, charge.QuoteVersion, charge.Amount, charge.Currency),
            Is.EqualTo((ChargeStatus.Creating, 2, 12m, "BRL")));

        var obsolete = Guid.NewGuid();
        await transport.SendAsync(Complete(obsolete, 1));
        Assert.That(await Poll(), Is.True);
        Assert.That(await Poll(), Is.False);
        Assert.That(await receipts.ContainsAsync(obsolete, default), Is.True);
        await transport.SendAsync(Issue(issueId));
        Assert.That(await Poll(), Is.True);
        Assert.That(await Poll(), Is.False);
        Assert.That(reader.Reads, Is.EqualTo(2));
        var expired = await ledger.RecordChargeOutcomeAsync(charge.ChargeId, new(ChargeStatus.Expired, "local-provider-order"));
        Assert.That(expired?.Status, Is.EqualTo(ChargeStatus.Expired));
        await transport.VerifyRedriveAsync(completion, completionId, Poll);

        var replay = Guid.NewGuid();
        await transport.SendAsync(Complete(replay, 2));
        Assert.That(await Poll(), Is.True);
        Assert.That(await Poll(), Is.False);
        Assert.That(await receipts.ContainsAsync(replay, default), Is.True);
        Assert.That(await ledger.FindCurrentChargeAsync(order), Is.EqualTo(expired));
        Assert.That(await ledger.ListChargesAsync(order), Is.EqualTo(new[] { expired }));
    }

    private DynamoDbPaymentLedger Ledger(IQuoteStore quotes, TimeProvider clock) => new(Client, quotes, clock,
        new(ChargesTable, OrderChargeStateTable, PaymentsTable, EventsTable, ChargesByOrder));

    private sealed class ReservationReader : IReservationReader
    {
        public OrderReservation? Reservation { get; set; }
        public int Reads { get; private set; }

        public Task<OrderReservation?> GetAsync(Guid orderId, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult(Reservation);
        }
    }
}
