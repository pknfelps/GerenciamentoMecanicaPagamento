using Amazon.DynamoDBv2;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;
using GerenciamentoMecanicaPagamento.Infrastructure.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace GerenciamentoMecanicaPagamento.Tests;

[NonParallelizable]
public sealed class DynamoDbInboxTests : DynamoDbLocalTests
{
    [Test]
    public async Task AReceiptConflictRollsBackTheQuoteAndOutboxWrites()
    {
        var quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
        var clock = TimeProvider.System;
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
        var order = Guid.NewGuid();
        var operation = Guid.NewGuid();
        var issueId = Guid.NewGuid();
        var completionId = Guid.NewGuid();
        Charge? starting = null;
        bool? receiptAtCreation = null;
        var provider = new PaymentProviderStub(async (request, cancellationToken) =>
        {
            starting = await ledger.FindCurrentChargeAsync(order, cancellationToken);
            receiptAtCreation = await receipts.ContainsAsync(completionId, cancellationToken);
            return PendingOrder(request);
        });
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IReservationReader>(reader)
            .AddSingleton<IQuoteStore>(quotes)
            .AddSingleton<IPaymentLedger>(ledger)
            .AddSingleton<IPaymentProvider>(provider)
            .AddSingleton(receipts)
            .AddSingleton(clock)
            .AddScoped<IInboxHandler, PaymentInboxHandler>()
            .BuildServiceProvider();
        using var inbox = new SqsInbox(transport.Client, new("local-payment"),
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SqsInbox>.Instance);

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
        Assert.That(provider.Creates, Is.Empty);

        var completion = Complete(completionId, 2);
        await transport.SendAsync(completion);
        Assert.That(await Poll(), Is.True);
        Assert.That(await receipts.ContainsAsync(completionId, default), Is.False);
        Assert.That(await ledger.FindCurrentChargeAsync(order), Is.Null);
        Assert.That(provider.Creates, Is.Empty);
        Assert.That(await quotes.TryDecideAsync(quote!.Decide(Guid.NewGuid(), QuoteDecisionType.Approve, null,
            clock.GetUtcNow()), default), Is.True);
        Assert.That(await Poll(), Is.True);
        Assert.That(await Poll(), Is.False);
        Assert.That(await receipts.ContainsAsync(completionId, default), Is.True);
        var charge = await ledger.FindCurrentChargeAsync(order);
        Assert.That(charge, Is.Not.Null);
        Assert.That(starting, Is.Not.Null);
        Assert.That(starting!.Status, Is.EqualTo(ChargeStatus.Creating));
        Assert.That(starting.ChargeId, Is.EqualTo(charge!.ChargeId));
        Assert.That(receiptAtCreation, Is.False);
        Assert.That((charge.Status, charge.QuoteVersion, charge.Amount, charge.Currency),
            Is.EqualTo((ChargeStatus.Pending, 2, 12m, "BRL")));
        var sent = provider.Creates.Single();
        Assert.That(sent.IdempotencyKey, Is.EqualTo(charge.ChargeId.ToString("D")));
        Assert.That(sent.ExternalReference, Is.EqualTo(sent.IdempotencyKey));
        Assert.That((sent.Amount, sent.Currency), Is.EqualTo((12m, "BRL")));
        var expected = PendingOrder(sent);
        Assert.That(charge.Provider.ResourceId, Is.EqualTo(expected.ResourceId));
        Assert.That(charge.QrData, Is.EqualTo(expected.QrData));
        Assert.That(charge.ExpiresAt, Is.EqualTo(expected.ExpiresAt));
        Assert.That((await ledger.ListPaymentsAsync(charge.ChargeId)).Single().Status, Is.EqualTo(PaymentStatus.Pending));

        var obsolete = Guid.NewGuid();
        await transport.SendAsync(Complete(obsolete, 1));
        Assert.That(await Poll(), Is.True);
        Assert.That(await Poll(), Is.False);
        Assert.That(await receipts.ContainsAsync(obsolete, default), Is.True);
        await transport.SendAsync(Issue(issueId));
        Assert.That(await Poll(), Is.True);
        Assert.That(await Poll(), Is.False);
        Assert.That(reader.Reads, Is.EqualTo(2));
        var expired = await ledger.RecordChargeOutcomeAsync(charge.ChargeId, new(ChargeStatus.Expired, expected.ResourceId));
        Assert.That(expired?.Status, Is.EqualTo(ChargeStatus.Expired));
        await transport.VerifyRedriveAsync(completion, Poll);

        var replay = Guid.NewGuid();
        await transport.SendAsync(Complete(replay, 2));
        Assert.That(await Poll(), Is.True);
        Assert.That(await Poll(), Is.False);
        Assert.That(await receipts.ContainsAsync(replay, default), Is.True);
        Assert.That(await ledger.FindCurrentChargeAsync(order), Is.EqualTo(expired));
        Assert.That(await ledger.ListChargesAsync(order), Is.EqualTo(new[] { expired }));
        Assert.That(provider.Creates, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AnUncertainResponseLeavesTheSameChargeAvailableForRedelivery()
    {
        var clock = TimeProvider.System;
        var quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
        var ledger = Ledger(quotes, clock);
        var receipts = new DynamoDbInbox(Client, EventsTable);
        var quote = await ApprovedQuoteAsync(quotes, clock);
        var message = Guid.NewGuid();
        var body = Completion(quote, message);
        var attempts = 0;
        var provider = new PaymentProviderStub((request, _) => Interlocked.Increment(ref attempts) == 1
            ? Task.FromException<ProviderOrder>(new PaymentProviderException(PaymentProviderFailureKind.Uncertain, "Simulação."))
            : Task.FromResult(PendingOrder(request)));
        using var services = ProviderServices(provider);
        var handler = Handler(quotes, ledger, receipts, clock, services);

        Assert.That(await handler.HandleAsync(body, default), Is.False);
        Assert.That(await receipts.ContainsAsync(message, default), Is.False);
        var unfinished = (await ledger.FindCurrentChargeAsync(quote.OrderId))!;
        Assert.That(unfinished.Status, Is.EqualTo(ChargeStatus.Creating));
        Assert.That(unfinished.Provider.ResourceId, Is.Null);

        Assert.That(await handler.HandleAsync(body, default), Is.True);
        Assert.That(await receipts.ContainsAsync(message, default), Is.True);
        var completed = (await ledger.FindCurrentChargeAsync(quote.OrderId))!;
        Assert.That(completed.ChargeId, Is.EqualTo(unfinished.ChargeId));
        Assert.That(completed.Status, Is.EqualTo(ChargeStatus.Pending));
        var expected = new ProviderChargeRequest(unfinished.ChargeId, quote.Total, quote.Currency);
        Assert.That(provider.Creates, Is.EqualTo(new[] { expected, expected }));
        Assert.That(await ledger.ListChargesAsync(quote.OrderId), Is.EqualTo(new[] { completed }));
    }

    [Test]
    public async Task ADefinitiveRejectionIsRecordedBeforeAcknowledgingAndNeverCreatesAnotherChargeOnReplay()
    {
        var clock = TimeProvider.System;
        var quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
        var ledger = Ledger(quotes, clock);
        var receipts = new DynamoDbInbox(Client, EventsTable);
        var quote = await ApprovedQuoteAsync(quotes, clock);
        var message = Guid.NewGuid();
        var provider = new PaymentProviderStub((_, _) => Task.FromException<ProviderOrder>(
            new PaymentProviderException(PaymentProviderFailureKind.Rejected, "Simulação.", HttpStatusCode.BadRequest)));
        using var services = ProviderServices(provider);
        var handler = Handler(quotes, ledger, receipts, clock, services);

        Assert.That(await handler.HandleAsync(Completion(quote, message), default), Is.True);
        Assert.That(await receipts.ContainsAsync(message, default), Is.True);
        var failed = (await ledger.FindCurrentChargeAsync(quote.OrderId))!;
        Assert.That(failed.Status, Is.EqualTo(ChargeStatus.CreationFailed));
        Assert.That(failed.CreationFailureCode, Is.EqualTo("provider_http_400"));
        Assert.That(failed.Provider.ResourceId, Is.Null);
        Assert.That(await ledger.ListPaymentsAsync(failed.ChargeId), Is.Empty);

        var replacement = (await ledger.ReplaceChargeAsync(new(quote.OrderId, failed.ChargeId, Guid.NewGuid(), true)))!;
        var replay = Guid.NewGuid();
        Assert.That(await handler.HandleAsync(Completion(quote, replay), default), Is.True);
        Assert.That(await receipts.ContainsAsync(replay, default), Is.True);
        Assert.That(provider.Creates, Has.Count.EqualTo(1));
        Assert.That(await ledger.FindChargeAsync(failed.ChargeId), Is.EqualTo(failed));
        Assert.That(await ledger.FindCurrentChargeAsync(quote.OrderId), Is.EqualTo(replacement));
    }

    [Test]
    public async Task ALinkedOrderIsConsultedAndAnAccreditedPaymentStillRequiresFinancialVerification()
    {
        var clock = TimeProvider.System;
        var quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
        var ledger = Ledger(quotes, clock);
        var receipts = new DynamoDbInbox(Client, EventsTable);
        var quote = await ApprovedQuoteAsync(quotes, clock);
        var message = Guid.NewGuid();
        ProviderOrder? visible = null;
        var provider = new PaymentProviderStub((request, _) =>
        {
            var pending = PendingOrder(request);
            visible = pending with
            {
                Status = "processed", PaidAmount = request.Amount, QrData = null,
                Transactions = [pending.Transactions.Single() with { Status = "processed", StatusDetail = "accredited" }]
            };
            return Task.FromResult(visible);
        }, (_, _) => Task.FromResult(visible!));
        using var services = ProviderServices(provider);
        var handler = Handler(quotes, ledger, receipts, clock, services);

        var body = Completion(quote, message);
        Assert.That(await handler.HandleAsync(body, default), Is.False);
        var linked = (await ledger.FindCurrentChargeAsync(quote.OrderId))!;
        Assert.That(linked.Status, Is.EqualTo(ChargeStatus.Creating));
        Assert.That(linked.Provider.ResourceId, Is.EqualTo(visible!.ResourceId));
        Assert.That(await handler.HandleAsync(body, default), Is.False);
        Assert.That(provider.Creates, Has.Count.EqualTo(1));
        Assert.That(provider.Lookups, Is.EqualTo(new[] { visible.ResourceId }));
        Assert.That(await receipts.ContainsAsync(message, default), Is.False);
        Assert.That(await ledger.ListPaymentsAsync(linked.ChargeId), Is.Empty);

        var payment = await ledger.RecordCreditAsync(linked.ChargeId, visible, visible.Transactions.Single().PaymentId, true);
        Assert.That(payment?.Status, Is.EqualTo(PaymentStatus.Approved));
        Assert.That(await handler.HandleAsync(body, default), Is.True);
        Assert.That(await ledger.FindCurrentChargeAsync(quote.OrderId), Has.Property(nameof(Charge.Status)).EqualTo(ChargeStatus.Paid));
        Assert.That(await receipts.ContainsAsync(message, default), Is.True);
        Assert.That(provider.Lookups, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ConcurrentDeliveriesUseOneChargeAndOnePendingPayment()
    {
        var clock = TimeProvider.System;
        var quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
        var ledger = Ledger(quotes, clock);
        var receipts = new DynamoDbInbox(Client, EventsTable);
        var quote = await ApprovedQuoteAsync(quotes, clock);
        var messages = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var requests = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new PaymentProviderStub(async (request, cancellationToken) =>
        {
            if (Interlocked.Increment(ref requests) == messages.Length)
                release.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return PendingOrder(request);
        });
        using var services = ProviderServices(provider);
        var handler = Handler(quotes, ledger, receipts, clock, services);

        var results = await Task.WhenAll(messages.Select(message => handler.HandleAsync(Completion(quote, message), default)));
        Assert.That(results, Is.EqualTo(new[] { true, true }));
        var charge = (await ledger.FindCurrentChargeAsync(quote.OrderId))!;
        var expected = new ProviderChargeRequest(charge.ChargeId, quote.Total, quote.Currency);
        Assert.That(provider.Creates, Is.EqualTo(new[] { expected, expected }));
        Assert.That(charge.Status, Is.EqualTo(ChargeStatus.Pending));
        Assert.That(await ledger.ListChargesAsync(quote.OrderId), Is.EqualTo(new[] { charge }));
        Assert.That((await ledger.ListPaymentsAsync(charge.ChargeId)).Single().Status, Is.EqualTo(PaymentStatus.Pending));
        foreach (var message in messages)
            Assert.That(await receipts.ContainsAsync(message, default), Is.True);
    }

    [Test]
    public async Task AProviderResponseWithDivergentAmountDoesNotMakeTheChargePayable()
    {
        var clock = TimeProvider.System;
        var quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
        var ledger = Ledger(quotes, clock);
        var receipts = new DynamoDbInbox(Client, EventsTable);
        var quote = await ApprovedQuoteAsync(quotes, clock);
        var message = Guid.NewGuid();
        var provider = new PaymentProviderStub((request, _) =>
            Task.FromResult(PendingOrder(request) with { TotalAmount = request.Amount + 1m }));
        using var services = ProviderServices(provider);
        var handler = Handler(quotes, ledger, receipts, clock, services);

        Assert.That(await handler.HandleAsync(Completion(quote, message), default), Is.False);
        Assert.That(await receipts.ContainsAsync(message, default), Is.False);
        var charge = (await ledger.FindCurrentChargeAsync(quote.OrderId))!;
        Assert.That(charge.Status, Is.EqualTo(ChargeStatus.Creating));
        Assert.That(charge.QrData, Is.Null);
        Assert.That(await ledger.ListPaymentsAsync(charge.ChargeId), Is.Empty);
    }

    [Test, Category("AwsEmulator")]
    public async Task ExhaustedCreationIsRedrivenWithTheOriginalMessageAndCheckout()
    {
        await using var transport = await SagaInboxTransport.OpenAsync("pagamento");
        var clock = TimeProvider.System;
        var quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
        var ledger = Ledger(quotes, clock);
        var receipts = new DynamoDbInbox(Client, EventsTable);
        var quote = await ApprovedQuoteAsync(quotes, clock);
        var messageId = Guid.NewGuid();
        var uncertain = true;
        var provider = new PaymentProviderStub((request, _) => uncertain
            ? Task.FromException<ProviderOrder>(new PaymentProviderException(PaymentProviderFailureKind.Uncertain, "Timeout simulado."))
            : Task.FromResult(PendingOrder(request))) { ExternalPosId = "ORIGINALPOS" };
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IPaymentProvider>(provider)
            .AddSingleton<IQuoteStore>(quotes)
            .AddSingleton<IPaymentLedger>(ledger)
            .AddSingleton(receipts)
            .AddSingleton(clock)
            .AddScoped<IInboxHandler, PaymentInboxHandler>()
            .BuildServiceProvider();
        using var inbox = new SqsInbox(transport.Client, new("local-payment"),
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SqsInbox>.Instance);

        var original = Completion(quote, messageId);
        await transport.SendAsync(original);
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            Assert.That(await inbox.PollOnceAsync(transport.QueueUrl, 1, default), Is.True);
            Assert.That(provider.Creates, Has.Count.EqualTo(attempt));
            Assert.That(await receipts.ContainsAsync(messageId, default), Is.False);
            Assert.That((await ledger.FindCurrentChargeAsync(quote.OrderId))!.Status, Is.EqualTo(ChargeStatus.Creating));
        }
        Assert.That(await inbox.PollOnceAsync(transport.QueueUrl, 1, default), Is.False);
        var waiting = (await ledger.FindCurrentChargeAsync(quote.OrderId))!;
        Assert.That(waiting.Provider.ExternalPosId, Is.EqualTo("ORIGINALPOS"));
        Assert.That(waiting.Provider.CreationRequestedAt, Is.Not.Null);

        uncertain = false;
        provider.ExternalPosId = "DIFFERENTPOS";
        await transport.RedriveAsync(original);
        TestContext.Out.WriteLine($"ReservationCompleted {messageId:D} recuperado da DLQ para a cobrança {waiting.ChargeId:D}.");
        Assert.That(await receipts.ContainsAsync(messageId, default), Is.False);
        Assert.That(await inbox.PollOnceAsync(transport.QueueUrl, 1, default), Is.True);
        Assert.That(await inbox.PollOnceAsync(transport.QueueUrl, 1, default), Is.False);
        Assert.That(await receipts.ContainsAsync(messageId, default), Is.True);
        var ready = (await ledger.FindCurrentChargeAsync(quote.OrderId))!;
        Assert.That(ready.ChargeId, Is.EqualTo(waiting.ChargeId));
        Assert.That(ready.Status, Is.EqualTo(ChargeStatus.Pending));
        Assert.That(provider.Creates, Is.EqualTo(Enumerable.Repeat(
            new ProviderChargeRequest(waiting.ChargeId, quote.Total, quote.Currency, "ORIGINALPOS"), 6)));
        Assert.That(await ledger.ListChargesAsync(quote.OrderId), Is.EqualTo(new[] { ready }));
    }

    [Test]
    public async Task AnUncertainCreationOutsideTheRetryWindowOnlyContinuesWhenItsOrderIsKnown()
    {
        var clock = new AdjustableClock();
        var quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
        var ledger = Ledger(quotes, clock);
        var receipts = new DynamoDbInbox(Client, EventsTable);
        var quote = await ApprovedQuoteAsync(quotes, clock);
        var message = Guid.NewGuid();
        var body = Completion(quote, message);
        ProviderOrder? providerOrder = null;
        var provider = new PaymentProviderStub((request, _) =>
        {
            providerOrder = PendingOrder(request);
            return Task.FromException<ProviderOrder>(new PaymentProviderException(PaymentProviderFailureKind.Uncertain, "Timeout simulado."));
        }, (_, _) => Task.FromResult(providerOrder!));
        using var services = ProviderServices(provider);
        var handler = Handler(quotes, ledger, receipts, clock, services);

        Assert.That(await handler.HandleAsync(body, default), Is.False);
        var waiting = (await ledger.FindCurrentChargeAsync(quote.OrderId))!;
        clock.Advance(TimeSpan.FromHours(24));

        Assert.That(await handler.HandleAsync(body, default), Is.False);
        Assert.That(provider.Creates, Has.Count.EqualTo(1));
        Assert.That(await ledger.FindCurrentChargeAsync(quote.OrderId), Is.EqualTo(waiting));
        Assert.That(await receipts.ContainsAsync(message, default), Is.False);

        await ledger.RecordChargeOutcomeAsync(waiting.ChargeId, new(ChargeStatus.Creating, providerOrder!.ResourceId));
        Assert.That(await handler.HandleAsync(body, default), Is.True);
        Assert.That(provider.Lookups, Is.EqualTo(new[] { providerOrder.ResourceId }));
        Assert.That(provider.Creates, Has.Count.EqualTo(1));
        Assert.That((await ledger.FindCurrentChargeAsync(quote.OrderId))!.Status, Is.EqualTo(ChargeStatus.Pending));
        Assert.That(await receipts.ContainsAsync(message, default), Is.True);
    }

    [Test]
    public async Task ARejectionOnRetryDoesNotProveAnEarlierUncertainRequestFailed()
    {
        var clock = TimeProvider.System;
        var quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
        var ledger = Ledger(quotes, clock);
        var receipts = new DynamoDbInbox(Client, EventsTable);
        var quote = await ApprovedQuoteAsync(quotes, clock);
        var message = Guid.NewGuid();
        var body = Completion(quote, message);
        var result = PaymentProviderFailureKind.Uncertain;
        var provider = new PaymentProviderStub((_, _) => Task.FromException<ProviderOrder>(
            new PaymentProviderException(result, "Falha simulada.")));
        using var services = ProviderServices(provider);
        var handler = Handler(quotes, ledger, receipts, clock, services);

        Assert.That(await handler.HandleAsync(body, default), Is.False);
        var waiting = (await ledger.FindCurrentChargeAsync(quote.OrderId))!;
        result = PaymentProviderFailureKind.Rejected;
        Assert.That(await handler.HandleAsync(body, default), Is.False);
        Assert.That(await ledger.FindCurrentChargeAsync(quote.OrderId), Is.EqualTo(waiting));
        Assert.That(await receipts.ContainsAsync(message, default), Is.False);
        Assert.That(provider.Creates, Has.Count.EqualTo(2));
    }

    private static PaymentInboxHandler Handler(DynamoDbQuoteStore quotes, DynamoDbPaymentLedger ledger, DynamoDbInbox receipts,
        TimeProvider clock, IServiceProvider services) =>
        new(receipts, quotes, ledger, services, clock, NullLogger<PaymentInboxHandler>.Instance);

    private static ServiceProvider ProviderServices(IPaymentProvider provider) =>
        new ServiceCollection().AddSingleton(provider).BuildServiceProvider();

    private static async Task<Quote> ApprovedQuoteAsync(DynamoDbQuoteStore quotes, TimeProvider clock)
    {
        var draft = new Quote(Guid.NewGuid(), 1, Guid.NewGuid(), clock.GetUtcNow(),
            [new(QuoteItemType.Service, Guid.NewGuid(), "Diagnóstico", 1, 24.95m, 24.95m)]);
        Assert.That(await quotes.TryIssueAsync(draft, null, default), Is.True);
        var approved = draft.Decide(Guid.NewGuid(), QuoteDecisionType.Approve, null, clock.GetUtcNow());
        Assert.That(await quotes.TryDecideAsync(approved, default), Is.True);
        return approved;
    }

    private static string Completion(Quote quote, Guid message) => JsonSerializer.Serialize(new
    {
        message_id = message, message_type = "ReservationCompleted", schema_version = 1,
        order_id = quote.OrderId, quote_version = quote.Version, lock_operation_id = quote.LockOperationId
    });

    private static ProviderOrder PendingOrder(ProviderChargeRequest request) =>
        new("ORDLOCAL001", request.ExternalReference, "created", request.Amount, null, request.Currency,
            [new("PAYLOCAL001", "created", request.Amount, request.Currency)], "qr-local",
            new DateTimeOffset(2026, 12, 3, 23, 0, 0, TimeSpan.Zero));

    private sealed class PaymentProviderStub(Func<ProviderChargeRequest, CancellationToken, Task<ProviderOrder>> create,
        Func<string, CancellationToken, Task<ProviderOrder>>? get = null) : IPaymentProvider
    {
        public string? ExternalPosId { get; set; }
        public ConcurrentQueue<ProviderChargeRequest> Creates { get; } = new();
        public ConcurrentQueue<string> Lookups { get; } = new();

        public Task<ProviderOrder> CreateAsync(ProviderChargeRequest request, CancellationToken cancellationToken)
        {
            Creates.Enqueue(request);
            return create(request, cancellationToken);
        }

        public Task RefundAsync(string resourceId, string idempotencyKey, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ProviderOrder> CancelAsync(string resourceId, string idempotencyKey, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ProviderOrder> GetAsync(string resourceId, CancellationToken cancellationToken)
        {
            Lookups.Enqueue(resourceId);
            return get is null ? throw new AssertionException("Consulta inesperada ao provedor simulado.") : get(resourceId, cancellationToken);
        }
    }

    private DynamoDbPaymentLedger Ledger(IQuoteStore quotes, TimeProvider clock) => new(Client, quotes, clock,
        new(ChargesTable, OrderChargeStateTable, PaymentsTable, EventsTable, ChargesByOrder));

    private sealed class AdjustableClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 3, 21, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
    }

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
