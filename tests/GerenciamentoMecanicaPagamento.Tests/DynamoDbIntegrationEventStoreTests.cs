using GerenciamentoMecanica.Observability;
using GerenciamentoMecanica.SignalTesting;
using Amazon.DynamoDBv2.Model;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;
using GerenciamentoMecanicaPagamento.Infrastructure.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.Net.Http.Json;

namespace GerenciamentoMecanicaPagamento.Tests;

[NonParallelizable]
public sealed class DynamoDbIntegrationEventStoreTests : DynamoDbLocalTests
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(1);
    private readonly TestClock clock = new();
    private IIntegrationEventStore events = null!;
    private IQuoteStore quotes = null!;
    private IPaymentLedger ledger = null!;
    private IPaymentNotificationLedger notifications = null!;

    [OneTimeSetUp]
    public void BuildStores()
    {
        events = new DynamoDbIntegrationEventStore(Client, EventsTable, clock);
        quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
        var paymentLedger = new DynamoDbPaymentLedger(Client, quotes, clock,
            new(ChargesTable, OrderChargeStateTable, PaymentsTable, EventsTable, ChargesByOrder));
        ledger = paymentLedger;
        notifications = paymentLedger;
    }

    [Test]
    public async Task FailureBeforeChargeIdentificationRetainsTheTechnicalNotificationKeyOnlyInLogsAndTraces()
    {
        using var signals = new SignalRecording();
        var key = "mercado-pago:event:" + DateTimeOffset.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var notice = new ProviderNotification(key, "mercado-pago", null, "order", "ORDTEST", "order.updated");
        await events.RegisterAsync(notice);
        var item = (await events.TryAcquireAsync(key, LeaseDuration))!;
        Assert.That(await events.TryFailAsync(Lease(item), "verification_unavailable", false), Is.True);
        var span = signals.Spans.Single();
        new SafeTraceProcessor().OnEnd(span);
        Assert.That(span.GetTagItem("notification_key"), Is.EqualTo(key));
        Assert.That(signals.Count(OperationSignals.TerminalFailures, "webhook.process"), Is.EqualTo(1));
        Assert.That(signals.Samples.SelectMany(x => x.Tags.Values).Any(x => Equals(x, key)), Is.False);
        Assert.That(ServiceTelemetry.LogFields([new("notification_key", "mercado-pago:event:PRIVATE_TOKEN")], null), Is.Empty);
        Assert.That(OperationSignals.NotificationKey("mercado-pago:order:ORD123:order.updated:2"), Is.True);
        Assert.That(OperationSignals.NotificationKey("mercado-pago:order:cliente@example.invalid:order.updated:2"), Is.False);
        signals.Evidence("webhook-failed-before-charge-correlation");
    }

    [Test]
    public async Task ConcurrentDeliveriesReuseTheFirstNotificationAndPreserveItsLifecycle()
    {
        var notification = Notice("resource-1");
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => events.RegisterAsync(notification)));
        var original = results[0];
        Assert.Multiple(() =>
        {
            Assert.That(results, Has.All.EqualTo(original));
            Assert.That(original.Status, Is.EqualTo(IntegrationEventStatus.Pending));
            Assert.That(original.ProviderEventId, Is.EqualTo(notification.ProviderEventId));
            Assert.That(original.AttemptCount, Is.Zero);
        });

        clock.Advance(LeaseDuration);
        var processing = (await events.TryAcquireAsync(notification.EventKey, LeaseDuration))!;
        var duplicate = await events.RegisterAsync(notification with { Action = "changed", ResourceId = "different" });
        Assert.Multiple(() =>
        {
            Assert.That(duplicate, Is.EqualTo(processing));
            Assert.That(duplicate.ReceivedAt, Is.EqualTo(original.ReceivedAt));
            Assert.That(duplicate.Action, Is.EqualTo(notification.Action));
            Assert.That(duplicate.ResourceId, Is.EqualTo(notification.ResourceId));
        });
    }

    [Test]
    public async Task LeaseIsExclusiveAndCannotBeUsedAfterItsDeadlineOrAfterTakeover()
    {
        using var signals = new SignalRecording();
        var original = await events.RegisterAsync(Notice("resource-fallback") with { ProviderEventId = null });
        var candidates = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => events.TryAcquireAsync(original.EventKey, LeaseDuration)));
        var first = candidates.Single(result => result is not null)!;
        var oldLease = Lease(first);
        Assert.Multiple(() =>
        {
            Assert.That(first.ProviderEventId, Is.Null);
            Assert.That(first.AttemptCount, Is.EqualTo(1));
            Assert.That(first.LastAttemptAt, Is.EqualTo(clock.GetUtcNow()));
            Assert.That(first.LeaseExpiresAt, Is.EqualTo(clock.GetUtcNow() + LeaseDuration));
        });
        Assert.That(await events.TryCompleteAsync(oldLease with { ProcessingToken = Guid.NewGuid() }), Is.False);

        clock.Advance(LeaseDuration);
        Assert.That(await events.TryCompleteAsync(oldLease), Is.False);
        Assert.That(await events.TryFailAsync(oldLease, "expired", retryable: true), Is.False);
        var replacement = (await events.TryAcquireAsync(original.EventKey, LeaseDuration))!;
        Assert.That(replacement.ProcessingToken, Is.Not.EqualTo(oldLease.ProcessingToken));
        Assert.That(replacement.AttemptCount, Is.EqualTo(2));
        Assert.That(await events.TryCompleteAsync(oldLease), Is.False);
        var chargeId = Guid.NewGuid();
        Assert.That(await events.TryCompleteAsync(Lease(replacement), chargeId), Is.True);
        var completed = (await events.FindAsync(original.EventKey))!;
        Assert.Multiple(() =>
        {
            Assert.That(completed.Status, Is.EqualTo(IntegrationEventStatus.Processed));
            Assert.That(completed.ProcessedAt, Is.EqualTo(clock.GetUtcNow()));
            Assert.That(completed.ChargeId, Is.EqualTo(chargeId));
            Assert.That(completed.ProcessingToken, Is.Null);
            Assert.That(completed.LeaseExpiresAt, Is.Null);
        });
        Assert.That(signals.Count(OperationSignals.TerminalFailures, "webhook.process"), Is.Zero);
        Assert.That(signals.Count(OperationSignals.Events, "webhook.process", "recovered"), Is.EqualTo(1));
        signals.Evidence("webhook-recovered-no-false-failure");
        Assert.That(await events.TryAcquireAsync(original.EventKey, LeaseDuration, resumeFailed: true), Is.Null);
    }

    [Test]
    public async Task RetryAndManualResumePreserveAttemptsAndLastErrorOnTheSameRecord()
    {
        using var signals = new SignalRecording();
        var original = await events.RegisterAsync(Notice("resource-2"));
        var first = (await events.TryAcquireAsync(original.EventKey, LeaseDuration))!;
        var charge = Guid.NewGuid();
        Assert.That(await events.TryFailAsync(Lease(first), "provider_timeout", retryable: true, chargeId: charge), Is.True);
        var pending = (await events.FindAsync(original.EventKey))!;
        Assert.Multiple(() =>
        {
            Assert.That(pending.Status, Is.EqualTo(IntegrationEventStatus.Pending));
            Assert.That(pending.LastErrorCode, Is.EqualTo("provider_timeout"));
            Assert.That(pending.ProcessingToken, Is.Null);
        });
        clock.Advance(TimeSpan.FromSeconds(10));
        var next = (await events.TryAcquireAsync(original.EventKey, LeaseDuration))!;
        Assert.That(await events.TryFailAsync(Lease(next), "provider_unavailable", retryable: false), Is.True);
        Assert.That(await events.TryAcquireAsync(original.EventKey, LeaseDuration), Is.Null);
        Assert.That(signals.Count(OperationSignals.TerminalFailures, "webhook.process"), Is.EqualTo(1));
        Assert.That(signals.Count(OperationSignals.Events, "webhook.process", "retry_scheduled"), Is.EqualTo(1));
        signals.Evidence("webhook-retry-and-failed");
        var manual = (await events.TryAcquireAsync(original.EventKey, LeaseDuration, resumeFailed: true))!;
        Assert.That(await events.TryCompleteAsync(Lease(manual), Guid.NewGuid()), Is.False);
        Assert.That(await events.TryCompleteAsync(Lease(manual)), Is.True);
        var completed = (await events.FindAsync(original.EventKey))!;
        Assert.Multiple(() =>
        {
            Assert.That(completed.AttemptCount, Is.EqualTo(3));
            Assert.That(completed.LastAttemptAt, Is.EqualTo(clock.GetUtcNow()));
            Assert.That(completed.LastErrorCode, Is.EqualTo("provider_unavailable"));
            Assert.That(completed.ChargeId, Is.EqualTo(charge));
            Assert.That(completed.ReceivedAt, Is.EqualTo(original.ReceivedAt));
        });
    }

    [Test]
    public async Task OutboxRecordsCannotBeClaimedAsProviderNotifications()
    {
        const string outboxKey = "outbox#guard";
        await Client.TransactWriteItemsAsync(new TransactWriteItemsRequest
        {
            TransactItems = [DynamoDbOutbox.Pending(EventsTable, outboxKey, "OS", clock.GetUtcNow(), new())]
        });
        Assert.ThrowsAsync<ArgumentException>(() => events.RegisterAsync(Notice("test") with { EventKey = outboxKey }));
        Assert.That(await events.FindAsync(outboxKey), Is.Null);
        Assert.That(await events.TryAcquireAsync(outboxKey, LeaseDuration, resumeFailed: true), Is.Null);
        Assert.That(await events.TryCompleteAsync(new(outboxKey, Guid.NewGuid())), Is.False);
        var stored = await ReadEventItemAsync(outboxKey);
        Assert.That(stored["record_type"].S, Is.EqualTo("OUTBOX"));
        Assert.That(stored["status"].S, Is.EqualTo("PENDING"));
    }

    [Test]
    public async Task SettlementClosesItsNotificationAndAnotherNoticeCanReplayTheSameCredit()
    {
        var charge = await CreateChargeAsync();
        var order = Credit(charge);
        var lease = await RegisterAndAcquireAsync(order.ResourceId);
        var confirmed = await notifications.RecordCreditAsync(lease, charge.ChargeId, order, "payment-1", true);
        var paid = await ledger.FindChargeAsync(charge.ChargeId);
        var stored = await events.FindAsync(lease.EventKey);
        var outbox = await ReadEventItemAsync(ConfirmationKey(charge));
        Assert.Multiple(() =>
        {
            Assert.That(confirmed!.Status, Is.EqualTo(PaymentStatus.Approved));
            Assert.That(paid!.Status, Is.EqualTo(ChargeStatus.Paid));
            Assert.That(paid.ConfirmedPaymentId, Is.EqualTo("payment-1"));
            Assert.That(stored!.Status, Is.EqualTo(IntegrationEventStatus.Processed));
            Assert.That(stored.ChargeId, Is.EqualTo(charge.ChargeId));
            Assert.That(stored.ProcessedAt, Is.EqualTo(clock.GetUtcNow()));
            Assert.That(stored.ProcessingToken, Is.Null);
            Assert.That(outbox["message"].M["message_type"].S, Is.EqualTo("PaymentConfirmed"));
        });

        var duplicateLease = await RegisterAndAcquireAsync(order.ResourceId);
        var replay = await notifications.RecordCreditAsync(duplicateLease, charge.ChargeId, order, "payment-1", false);
        Assert.That(replay, Is.EqualTo(confirmed));
        Assert.That((await events.FindAsync(duplicateLease.EventKey))!.Status, Is.EqualTo(IntegrationEventStatus.Processed));
        Assert.That((await ReadEventItemAsync(ConfirmationKey(charge)))["message_id"].S, Is.EqualTo(outbox["message_id"].S));
    }

    [Test]
    public async Task AVerifiedRepeatWithDivergentAmountFailsItsNoticeAndPreservesTheFirstSettlement()
    {
        var charge = await CreateChargeAsync();
        var order = Credit(charge);
        var accepted = await RegisterAndAcquireAsync(order.ResourceId);
        await notifications.RecordCreditAsync(accepted, charge.ChargeId, order, "payment-1", true);
        var settlement = await ReadEventItemAsync(ConfirmationKey(charge));

        var divergent = await RegisterAndAcquireAsync(order.ResourceId);
        await notifications.RecordCreditAsync(divergent, charge.ChargeId, order with { TotalAmount = 0.01m }, "payment-1", true);
        var failed = (await events.FindAsync(divergent.EventKey))!;
        Assert.That(failed.Status, Is.EqualTo(IntegrationEventStatus.Failed));
        Assert.That(failed.LastErrorCode, Is.EqualTo("amount_or_currency_mismatch"));
        Assert.That((await ledger.FindChargeAsync(charge.ChargeId))!.Status, Is.EqualTo(ChargeStatus.Paid));
        Assert.That((await ReadEventItemAsync(ConfirmationKey(charge)))["message_id"].S, Is.EqualTo(settlement["message_id"].S));
    }

    [TestCase("expired")]
    [TestCase("superseded")]
    [TestCase("wrong-resource")]
    [TestCase("wrong-provider")]
    [TestCase("different-charge")]
    public async Task ALeaseMayOnlySettleItsOwnChargeWhileItIsValid(string mismatch)
    {
        var charge = await CreateChargeAsync();
        var order = Credit(charge);
        var lease = await RegisterAndAcquireAsync(mismatch == "wrong-resource" ? "different-order" : order.ResourceId,
            mismatch == "wrong-provider" ? "another-provider" : "mercado-pago");
        if (mismatch == "different-charge")
        {
            Assert.That(await events.TryFailAsync(lease, "retry", true, Guid.NewGuid()), Is.True);
            lease = Lease((await events.TryAcquireAsync(lease.EventKey, LeaseDuration))!);
        }
        if (mismatch is "expired" or "superseded")
            clock.Advance(LeaseDuration);
        if (mismatch == "superseded")
            Assert.That(await events.TryAcquireAsync(lease.EventKey, LeaseDuration), Is.Not.Null);

        Assert.That(await notifications.RecordCreditAsync(lease, charge.ChargeId, order, "payment-1", true), Is.Null);
        Assert.That(await ledger.FindChargeAsync(charge.ChargeId), Is.EqualTo(charge));
        Assert.That(await ledger.FindPaymentAsync(charge.ChargeId, "payment-1"), Is.Null);
        Assert.That(await ReadEventItemAsync(ConfirmationKey(charge)), Is.Empty);
        Assert.That((await events.FindAsync(lease.EventKey))!.Status, Is.EqualTo(IntegrationEventStatus.Processing));
    }

    [Test]
    public async Task AFailedOutboxWriteRollsBackTheChargePaymentAndNotificationTogether()
    {
        var charge = await CreateChargeAsync();
        var order = Credit(charge);
        var lease = await RegisterAndAcquireAsync(order.ResourceId);
        var before = await events.FindAsync(lease.EventKey);
        var key = IntegrationEventDocument.Key(ConfirmationKey(charge));
        await Client.PutItemAsync(EventsTable, key);

        var failure = Assert.ThrowsAsync<TransactionCanceledException>(() =>
            notifications.RecordCreditAsync(lease, charge.ChargeId, order, "payment-1", true));
        Assert.That(failure!.CancellationReasons[^1].Code, Is.EqualTo("ConditionalCheckFailed"));
        Assert.That(await ledger.FindChargeAsync(charge.ChargeId), Is.EqualTo(charge));
        Assert.That(await ledger.FindPaymentAsync(charge.ChargeId, "payment-1"), Is.Null);
        Assert.That(await events.FindAsync(lease.EventKey), Is.EqualTo(before));

        await Client.DeleteItemAsync(EventsTable, key);
        Assert.That(await notifications.RecordCreditAsync(lease, charge.ChargeId, order, "payment-1", true), Is.Not.Null);
        Assert.That((await events.FindAsync(lease.EventKey))!.Status, Is.EqualTo(IntegrationEventStatus.Processed));
    }

    [Test]
    public async Task AVerifiedCreditWithDivergentValueIsRecordedForReviewAndFailsTheNotice()
    {
        var charge = await CreateChargeAsync();
        var order = Credit(charge) with { PaidAmount = 0.01m };
        var lease = await RegisterAndAcquireAsync(order.ResourceId);
        var review = await notifications.RecordCreditAsync(lease, charge.ChargeId, order, "payment-1", true);
        var stored = (await events.FindAsync(lease.EventKey))!;
        Assert.Multiple(() =>
        {
            Assert.That(review!.Status, Is.EqualTo(PaymentStatus.ReviewRequired));
            Assert.That(stored.Status, Is.EqualTo(IntegrationEventStatus.Failed));
            Assert.That(stored.LastErrorCode, Is.EqualTo(review.ReviewReason));
            Assert.That(stored.ChargeId, Is.EqualTo(charge.ChargeId));
            Assert.That(stored.ProcessedAt, Is.Null);
        });
        Assert.That(await ledger.FindChargeAsync(charge.ChargeId), Is.EqualTo(charge));
        Assert.That(await ledger.FindPaymentAsync(charge.ChargeId, "payment-1"), Is.EqualTo(review));
        Assert.That(await ReadEventItemAsync(ConfirmationKey(charge)), Is.Empty);
    }

    [Test]
    public async Task ANonCreditNoticeAppliesTheChargeAndAttemptStatesTogether()
    {
        var charge = await CreateChargeAsync();
        var resourceId = charge.Provider.ResourceId!;
        var lease = await RegisterAndAcquireAsync(resourceId);
        var attempt = new ProviderTransaction("payment-1", "expired", charge.Amount, charge.Currency);
        var outcome = new ChargeNotificationOutcome(charge.ChargeId, resourceId, new(ChargeStatus.Expired, resourceId),
            new(attempt, PaymentStatus.Expired));
        Assert.That(await notifications.ApplyOutcomeAsync(lease with { ProcessingToken = Guid.NewGuid() }, outcome), Is.False);
        Assert.That(await ledger.FindChargeAsync(charge.ChargeId), Is.EqualTo(charge));
        Assert.That(await ledger.FindPaymentAsync(charge.ChargeId, "payment-1"), Is.Null);
        Assert.That(await notifications.ApplyOutcomeAsync(lease, outcome), Is.True);
        Assert.That((await ledger.FindChargeAsync(charge.ChargeId))!.Status, Is.EqualTo(ChargeStatus.Expired));
        Assert.That((await ledger.FindPaymentAsync(charge.ChargeId, "payment-1"))!.Status, Is.EqualTo(PaymentStatus.Expired));
        Assert.That((await events.FindAsync(lease.EventKey))!.Status, Is.EqualTo(IntegrationEventStatus.Processed));

        var oldLease = await RegisterAndAcquireAsync(resourceId);
        var oldOutcome = outcome with
        {
            ChargeOutcome = new(ChargeStatus.Pending, resourceId, "qr"),
            PaymentAttempt = new(attempt with { Status = "created" }, PaymentStatus.Pending)
        };
        Assert.That(await notifications.ApplyOutcomeAsync(oldLease, oldOutcome), Is.True);
        Assert.That((await ledger.FindChargeAsync(charge.ChargeId))!.Status, Is.EqualTo(ChargeStatus.Expired));
        Assert.That((await ledger.FindPaymentAsync(charge.ChargeId, "payment-1"))!.Status, Is.EqualTo(PaymentStatus.Expired));
    }

    [Test]
    public async Task RefundingTheExcessClosesItsNoticeAndPreservesTheSettledCharge()
    {
        var charge = await CreateChargeAsync();
        var resourceId = charge.Provider.ResourceId!;
        await ledger.RecordChargeOutcomeAsync(charge.ChargeId, new(ChargeStatus.Expired, resourceId));
        var replacement = (await ledger.ReplaceChargeAsync(new(charge.OrderId, charge.ChargeId, Guid.NewGuid(), true)))!;
        var current = (await ledger.RecordChargeOutcomeAsync(replacement.ChargeId,
            new(ChargeStatus.Pending, "replacement-resource", "qr")))!;
        await ledger.RecordCreditAsync(charge.ChargeId, Credit(charge), "payment-1", true);
        await ledger.RecordCreditAsync(current.ChargeId, Credit(current, "original-payment"), "original-payment", true);
        var planned = (await ledger.PrepareVerifiedRefundAsync(charge.ChargeId, "payment-1"))!.Refund!;
        var lease = await RegisterAndAcquireAsync(resourceId);

        var refunded = await notifications.ConfirmRefundAsync(lease, charge.ChargeId, planned.OperationId,
            resourceId, "refund-1", planned.Amount);
        Assert.That(refunded!.Status, Is.EqualTo(ChargeStatus.Refunded));
        Assert.That((await ledger.FindPaymentAsync(charge.ChargeId, "payment-1"))!.Status, Is.EqualTo(PaymentStatus.Refunded));
        Assert.That((await ledger.FindCurrentChargeAsync(charge.OrderId))!.Status, Is.EqualTo(ChargeStatus.Paid));
        Assert.That((await events.FindAsync(lease.EventKey))!.Status, Is.EqualTo(IntegrationEventStatus.Processed));
    }

    [Test]
    public async Task ProcessorRetriesAtIncreasingIntervalsAndCanResumeTheSameNotification()
    {
        using var signals = new SignalRecording();
        var charge = await CreateChargeAsync();
        var provider = new StubProvider(Credit(charge)) { Unavailable = true };
        var order = new OrderStateReader(new("WaitingForPayment", charge.QuoteVersion));
        var processor = new NotificationProcessor(events, provider, ledger, notifications, order, clock);
        var notice = Notice(charge.Provider.ResourceId!);
        await events.RegisterAsync(notice);
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            Assert.That(await events.FindDueAsync(200), Does.Contain(notice.EventKey));
            await processor.ProcessAsync(notice.EventKey, default);
            var stored = (await events.FindAsync(notice.EventKey))!;
            Assert.That(stored.AttemptCount, Is.EqualTo(attempt));
            Assert.That(stored.CycleAttemptCount, Is.EqualTo(attempt));
            Assert.That(stored.LastErrorCode, Is.EqualTo("verification_unavailable"));
            Assert.That(stored.Status, Is.EqualTo(attempt == 5 ? IntegrationEventStatus.Failed : IntegrationEventStatus.Pending));
            Assert.That(await events.FindDueAsync(200), Does.Not.Contain(notice.EventKey));
            await processor.ProcessAsync(notice.EventKey, default);
            Assert.That(provider.Calls, Is.EqualTo(attempt));
            clock.Advance(TimeSpan.FromSeconds(1 << (attempt - 1)));
        }

        Assert.That(signals.Count(OperationSignals.TerminalFailures, "webhook.process"), Is.EqualTo(1));
        Assert.That(signals.Count(OperationSignals.Events, "webhook.process", "retry_scheduled"), Is.EqualTo(4));
        Assert.That(await events.TryResumeAsync(notice.EventKey), Is.True);
        Assert.That(await events.TryResumeAsync(notice.EventKey), Is.False);
        provider.Unavailable = false;
        await processor.ProcessAsync(notice.EventKey, default);
        var completed = (await events.FindAsync(notice.EventKey))!;
        Assert.That((completed.Status, completed.AttemptCount, completed.CycleAttemptCount, completed.ChargeId),
            Is.EqualTo((IntegrationEventStatus.Processed, 6, 1, (Guid?)charge.ChargeId)));
        Assert.That(await events.FindDueAsync(200), Does.Not.Contain(notice.EventKey));
        Assert.That((await ledger.FindChargeAsync(charge.ChargeId))!.Status, Is.EqualTo(ChargeStatus.Paid));
        Assert.That((await ReadEventItemAsync(ConfirmationKey(charge)))["message"].M["message_type"].S, Is.EqualTo("PaymentConfirmed"));

        Assert.That(signals.Count(OperationSignals.Events, "webhook.process", "recovered"), Is.EqualTo(1));
        signals.Evidence("webhook-processor-recovered");
        var confirmation = await ReadEventItemAsync(ConfirmationKey(charge));
        var repeated = Notice(charge.Provider.ResourceId!);
        await events.RegisterAsync(repeated);
        await processor.ProcessAsync(repeated.EventKey, default);
        var originalConfirmation = await ReadEventItemAsync(ConfirmationKey(charge));
        Assert.That((await events.FindAsync(repeated.EventKey))!.Status, Is.EqualTo(IntegrationEventStatus.Processed));
        Assert.That(originalConfirmation["message"].M["charge_id"].S, Is.EqualTo(charge.ChargeId.ToString("D")));
        Assert.That(originalConfirmation["message_id"].S, Is.EqualTo(confirmation["message_id"].S));
        Assert.That((await ledger.ListPaymentsAsync(charge.ChargeId)).Single().Status, Is.EqualTo(PaymentStatus.Approved));
        Assert.That(order.Calls, Is.EqualTo(1));
    }

    [Test]
    public async Task HostedWorkerPicksUpAnIndexedNotificationWithTheRegisteredAdapters()
    {
        var charge = await CreateChargeAsync();
        var notice = Notice(charge.Provider.ResourceId!);
        await events.RegisterAsync(notice);
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration["Notifications:Enabled"] = "true";
        builder.Services.AddSingleton(events);
        builder.Services.AddSingleton(ledger);
        builder.Services.AddSingleton(notifications);
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddSingleton<IPaymentProvider>(new StubProvider(Credit(charge)));
        builder.Services.AddSingleton<IOrderPaymentState>(new OrderStateReader(new("WaitingForPayment", charge.QuoteVersion)));
        builder.Services.AddNotificationWorker(builder.Configuration);
        using var worker = builder.Build();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(deadline.Token);
        try
        {
            while ((await events.FindAsync(notice.EventKey, deadline.Token))!.Status != IntegrationEventStatus.Processed)
                await Task.Delay(TimeSpan.FromMilliseconds(50), deadline.Token);
            Assert.That((await ledger.FindChargeAsync(charge.ChargeId))!.Status, Is.EqualTo(ChargeStatus.Paid));
        }
        finally
        {
            await worker.StopAsync();
        }
    }

    [Test]
    public async Task ExpiredFifthLeaseStopsWithoutAnotherAttempt()
    {
        using var signals = new SignalRecording();
        var notice = Notice("local-abandoned");
        await events.RegisterAsync(notice);
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            var claimed = (await events.TryAcquireAsync(notice.EventKey, LeaseDuration))!;
            Assert.That(claimed.CycleAttemptCount, Is.EqualTo(attempt));
            clock.Advance(LeaseDuration);
        }

        Assert.That(await events.FindDueAsync(200), Does.Contain(notice.EventKey));
        Assert.That(await events.TryAcquireAsync(notice.EventKey, LeaseDuration), Is.Null);
        var failed = (await events.FindAsync(notice.EventKey))!;
        Assert.That(failed.Status, Is.EqualTo(IntegrationEventStatus.Failed));
        Assert.That(failed.AttemptCount, Is.EqualTo(5));
        Assert.That(await events.TryAcquireAsync(notice.EventKey, LeaseDuration), Is.Null);
        Assert.That(signals.Count(OperationSignals.TerminalFailures, "webhook.process"), Is.EqualTo(1));
        signals.Evidence("webhook-expired-fifth-lease");
        Assert.That(await events.FindDueAsync(200), Does.Not.Contain(notice.EventKey));
    }

    [TestCase("wrong-resource", IntegrationEventStatus.Failed, null)]
    [TestCase("wrong-amount", IntegrationEventStatus.Failed, PaymentStatus.ReviewRequired)]
    [TestCase("wrong-currency", IntegrationEventStatus.Failed, PaymentStatus.ReviewRequired)]
    [TestCase("wrong-version", IntegrationEventStatus.Processed, PaymentStatus.ReviewRequired)]
    [TestCase("awaiting-credit", IntegrationEventStatus.Processed, PaymentStatus.Pending)]
    public async Task ProcessorRequiresLinkedAccreditedFundsAndTheApprovedOrderVersion(
        string scenario, IntegrationEventStatus expected, PaymentStatus? paymentStatus)
    {
        var charge = await CreateChargeAsync();
        var verified = Credit(charge);
        verified = scenario switch
        {
            "wrong-resource" => verified with { ResourceId = "another-resource" },
            "wrong-amount" => verified with { PaidAmount = verified.PaidAmount - 1 },
            "wrong-currency" => verified with { Currency = "USD" },
            "awaiting-credit" => verified with
            {
                Status = "created", PaidAmount = null, QrData = "qr",
                Transactions = [verified.Transactions[0] with { Status = "created", StatusDetail = null }]
            },
            _ => verified
        };
        var provider = new StubProvider(verified);
        var order = new OrderStateReader(new("WaitingForPayment", scenario == "wrong-version" ? 2 : charge.QuoteVersion));
        var processor = new NotificationProcessor(events, provider, ledger, notifications, order, clock);
        var notice = Notice(charge.Provider.ResourceId!);
        await events.RegisterAsync(notice);

        await processor.ProcessAsync(notice.EventKey, default);

        Assert.That((await events.FindAsync(notice.EventKey))!.Status, Is.EqualTo(expected));
        Assert.That((await ledger.FindCurrentChargeAsync(charge.OrderId))!.Status, Is.EqualTo(ChargeStatus.Pending));
        Assert.That((await ledger.FindPaymentAsync(charge.ChargeId, "payment-1"))?.Status, Is.EqualTo(paymentStatus));
        Assert.That(await ReadEventItemAsync(ConfirmationKey(charge)), Is.Empty);
        Assert.That(provider.LastResourceId, Is.EqualTo(notice.ResourceId));
    }

    [TestCase("credited", IntegrationEventStatus.Processed, PaymentStatus.Approved, null)]
    [TestCase("other-provider-order", IntegrationEventStatus.Failed, null, "provider_order_mismatch")]
    [TestCase("other-external-reference", IntegrationEventStatus.Failed, null, "provider_order_mismatch")]
    [TestCase("partial-credit", IntegrationEventStatus.Failed, PaymentStatus.ReviewRequired, "amount_or_currency_mismatch")]
    [TestCase("different-paid-totals", IntegrationEventStatus.Failed, PaymentStatus.ReviewRequired, "amount_or_currency_mismatch")]
    [TestCase("other-payment-currency", IntegrationEventStatus.Failed, PaymentStatus.ReviewRequired, "amount_or_currency_mismatch")]
    [TestCase("credit-not-yet-visible", IntegrationEventStatus.Pending, null, "credit_not_confirmed")]
    public async Task ProcessorVerifiesTheOrdersClientResponseBeforeWritingFinancialEffects(
        string scenario, IntegrationEventStatus expectedEvent, PaymentStatus? expectedPayment, string? expectedError)
    {
        var charge = await CreateChargeAsync();
        var notice = Notice(charge.Provider.ResourceId!);
        var payload = new
        {
            id = scenario == "other-provider-order" ? "ORD-OTHER" : notice.ResourceId,
            external_reference = scenario == "other-external-reference" ? "other-reference" : charge.ChargeId.ToString("D"),
            type = "qr",
            status = "processed",
            currency = "BRL",
            total_amount = "23.50",
            total_paid_amount = "23.50",
            paid_amount = scenario == "different-paid-totals" ? "23.49" : null,
            transactions = new
            {
                payments = new[]
                {
                    new
                    {
                        id = "PAY-123",
                        status = "processed",
                        status_detail = scenario == "credit-not-yet-visible" ? "pending" : "accredited",
                        amount = "23.50",
                        paid_amount = scenario == "partial-credit" ? "23.49" : "23.50",
                        currency = scenario == "other-payment-currency" ? "USD" : "BRL"
                    }
                }
            }
        };
        var getCalls = 0;
        using var fixture = new MercadoPagoOrdersClientTests.Fixture((request, _) =>
        {
            getCalls++;
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Get));
            Assert.That(request.RequestUri!.AbsolutePath, Is.EqualTo($"/v1/orders/{notice.ResourceId}"));
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = JsonContent.Create(payload) });
        });
        var order = new OrderStateReader(new("WaitingForPayment", charge.QuoteVersion));
        var processor = new NotificationProcessor(events, fixture.Provider, ledger, notifications, order, clock);
        await events.RegisterAsync(notice);

        await processor.ProcessAsync(notice.EventKey, default);

        var stored = (await events.FindAsync(notice.EventKey))!;
        var payment = await ledger.FindPaymentAsync(charge.ChargeId, "PAY-123");
        var confirmation = await ReadEventItemAsync(ConfirmationKey(charge));
        var approved = expectedPayment == PaymentStatus.Approved;
        Assert.Multiple(() =>
        {
            Assert.That(stored.Status, Is.EqualTo(expectedEvent));
            Assert.That(stored.LastErrorCode, Is.EqualTo(expectedError));
            Assert.That(stored.CycleAttemptCount, Is.EqualTo(1));
            Assert.That(payment?.Status, Is.EqualTo(expectedPayment));
            Assert.That(payment?.ReviewReason,
                Is.EqualTo(expectedPayment == PaymentStatus.ReviewRequired ? expectedError : null));
            Assert.That(getCalls, Is.EqualTo(1));
            Assert.That(order.Calls, Is.EqualTo(approved ? 1 : 0));
        });
        Assert.That((await ledger.FindChargeAsync(charge.ChargeId))!.Status,
            Is.EqualTo(approved ? ChargeStatus.Paid : ChargeStatus.Pending));
        if (approved)
            Assert.That(confirmation["message"].M["message_type"].S, Is.EqualTo("PaymentConfirmed"));
        else
            Assert.That(confirmation, Is.Empty);
    }

    [TestCase("created", "created", ChargeStatus.Pending, PaymentStatus.Pending)]
    [TestCase("expired", "created", ChargeStatus.Expired, PaymentStatus.Pending)]
    [TestCase("expired", "expired", ChargeStatus.Expired, PaymentStatus.Expired)]
    [TestCase("expired", null, ChargeStatus.Expired, null)]
    [TestCase("canceled", "canceled", ChargeStatus.Cancelled, PaymentStatus.Cancelled)]
    public async Task ProcessorMapsTheOrderAndTheIdentifiedTransactionIndependently(
        string orderStatus, string? transactionStatus, ChargeStatus expectedCharge, PaymentStatus? expectedPayment)
    {
        var charge = await CreateChargeAsync();
        var verified = Credit(charge);
        var transactions = transactionStatus is null
            ? Array.Empty<ProviderTransaction>()
            : new[] { verified.Transactions[0] with { Status = transactionStatus, StatusDetail = null } };
        var provider = new StubProvider(verified with
        {
            Status = orderStatus, PaidAmount = null, Transactions = transactions, QrData = "qr"
        });
        var order = new OrderStateReader(new("WaitingForPayment", charge.QuoteVersion));
        var processor = new NotificationProcessor(events, provider, ledger, notifications, order, clock);
        var notice = Notice(charge.Provider.ResourceId!);
        await events.RegisterAsync(notice);

        await processor.ProcessAsync(notice.EventKey, default);

        Assert.That((await events.FindAsync(notice.EventKey))!.Status, Is.EqualTo(IntegrationEventStatus.Processed));
        Assert.That((await ledger.FindCurrentChargeAsync(charge.OrderId))!.Status, Is.EqualTo(expectedCharge));
        Assert.That((await ledger.FindPaymentAsync(charge.ChargeId, "payment-1"))?.Status, Is.EqualTo(expectedPayment));
        Assert.That(await ReadEventItemAsync(ConfirmationKey(charge)), Is.Empty);
        Assert.That(order.Calls, Is.Zero);
    }

    [TestCase(ChargeStatus.Expired, "expired")]
    [TestCase(ChargeStatus.Cancelled, "canceled")]
    public async Task ProcessorRechecksALateNoticeAndConfirmsOnlyTheCurrentChargeOnce(ChargeStatus terminal, string status)
    {
        var charge = await CreateChargeAsync();
        await ledger.RecordChargeOutcomeAsync(charge.ChargeId, new(terminal, charge.Provider.ResourceId));
        var credit = Credit(charge);
        var provider = new StubProvider(credit with
        {
            Status = status, PaidAmount = null,
            Transactions = [credit.Transactions[0] with { Status = status, StatusDetail = null }]
        });
        var order = new OrderStateReader(new("WaitingForPayment", charge.QuoteVersion));
        var processor = new NotificationProcessor(events, provider, ledger, notifications, order, clock);

        var uncredited = await ProcessNoticeAsync(processor, charge);
        Assert.That(uncredited.Status, Is.EqualTo(IntegrationEventStatus.Processed));
        Assert.That((await ledger.FindChargeAsync(charge.ChargeId))!.Status, Is.EqualTo(terminal));
        Assert.That(await ReadEventItemAsync(ConfirmationKey(charge)), Is.Empty);

        provider.Response = credit;
        Assert.That((await ProcessNoticeAsync(processor, charge)).Status, Is.EqualTo(IntegrationEventStatus.Processed));
        var confirmed = (await ledger.FindChargeAsync(charge.ChargeId))!;
        var attempt = (await ledger.FindPaymentAsync(charge.ChargeId, "payment-1"))!;
        var outbox = await ReadEventItemAsync(ConfirmationKey(charge));
        Assert.That(confirmed.Status, Is.EqualTo(ChargeStatus.Paid));
        Assert.That(attempt.Status, Is.EqualTo(PaymentStatus.Approved));
        Assert.That(outbox["message"].M["charge_id"].S, Is.EqualTo(charge.ChargeId.ToString("D")));

        order.Unavailable = true;
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.That((await ProcessNoticeAsync(processor, charge)).Status, Is.EqualTo(IntegrationEventStatus.Processed));
        Assert.That(await ledger.FindPaymentAsync(charge.ChargeId, "payment-1"), Is.EqualTo(attempt));
        Assert.That((await ReadEventItemAsync(ConfirmationKey(charge)))["message_id"].S, Is.EqualTo(outbox["message_id"].S));
        Assert.That(order.Calls, Is.EqualTo(1));
        Assert.That(provider.Calls, Is.EqualTo(3));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ProcessorRecordsBothDistinctCreditsWithoutReplacingTheFirstSettlement(bool alreadySettled)
    {
        var charge = await CreateChargeAsync();
        var credit = Credit(charge);
        var provider = new StubProvider(credit);
        var order = new OrderStateReader(new("WaitingForPayment", charge.QuoteVersion));
        var processor = new NotificationProcessor(events, provider, ledger, notifications, order, clock);
        if (alreadySettled)
            Assert.That((await ProcessNoticeAsync(processor, charge)).Status, Is.EqualTo(IntegrationEventStatus.Processed));

        var original = await ledger.FindPaymentAsync(charge.ChargeId, "payment-1");
        var originalEvent = await ReadEventItemAsync(ConfirmationKey(charge));
        provider.Response = credit with
        {
            PaidAmount = charge.Amount * 2m,
            Transactions = [credit.Transactions[0], credit.Transactions[0] with { PaymentId = "payment-2" }]
        };
        order.Unavailable = true;
        var observed = await ProcessNoticeAsync(processor, charge);
        var expectedReason = alreadySettled ? "additional_credit" : "ambiguous_provider_credit";
        var expectedStatus = alreadySettled ? IntegrationEventStatus.Processed : IntegrationEventStatus.Failed;
        Assert.That(observed.Status, Is.EqualTo(expectedStatus));
        Assert.That(observed.LastErrorCode, Is.EqualTo(alreadySettled ? null : expectedReason));
        var stored = (await ledger.ListPaymentsAsync(charge.ChargeId)).OrderBy(payment => payment.ProviderPaymentId).ToArray();
        Assert.That(stored.Select(payment => payment.ProviderPaymentId), Is.EqualTo(new[] { "payment-1", "payment-2" }));
        Assert.That(stored[1].Status, Is.EqualTo(PaymentStatus.ReviewRequired));
        Assert.That(stored[1].ReviewReason, Is.EqualTo(expectedReason));
        var finalEvent = await ReadEventItemAsync(ConfirmationKey(charge));
        if (alreadySettled)
        {
            Assert.That(stored[0], Is.EqualTo(original));
            Assert.That(finalEvent["message_id"].S, Is.EqualTo(originalEvent["message_id"].S));
            Assert.That((await ledger.FindCurrentChargeAsync(charge.OrderId))?.ConfirmedPaymentId, Is.EqualTo("payment-1"));
        }
        else
        {
            Assert.That(stored[0].Status, Is.EqualTo(PaymentStatus.ReviewRequired));
            Assert.That(stored[0].ReviewReason, Is.EqualTo(expectedReason));
            Assert.That((await ledger.FindCurrentChargeAsync(charge.OrderId))?.Status, Is.EqualTo(ChargeStatus.Pending));
            Assert.That(finalEvent, Is.Empty);
        }

        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.That((await ProcessNoticeAsync(processor, charge)).Status, Is.EqualTo(expectedStatus));
        Assert.That(await ledger.ListPaymentsAsync(charge.ChargeId), Is.EquivalentTo(stored));
        Assert.That(order.Calls, Is.EqualTo(alreadySettled ? 1 : 0));
    }

    [Test]
    public async Task ProcessorReviewsALateCreditFromAReplacedChargeWithoutWaitingForOs()
    {
        var previous = await CreateChargeAsync();
        await ledger.RecordChargeOutcomeAsync(previous.ChargeId, new(ChargeStatus.Expired, previous.Provider.ResourceId));
        var next = (await ledger.ReplaceChargeAsync(new(previous.OrderId, previous.ChargeId, Guid.NewGuid(), true)))!;
        next = (await ledger.RecordChargeOutcomeAsync(next.ChargeId, new(ChargeStatus.Pending, "replacement-order", "qr")))!;

        var provider = new StubProvider(Credit(next));
        var order = new OrderStateReader(new("WaitingForPayment", next.QuoteVersion));
        var processor = new NotificationProcessor(events, provider, ledger, notifications, order, clock);
        Assert.That((await ProcessNoticeAsync(processor, next)).Status, Is.EqualTo(IntegrationEventStatus.Processed));
        var first = (await ReadEventItemAsync(ConfirmationKey(next)))["message_id"].S;

        order.Unavailable = true;
        provider.Response = Credit(previous);
        Assert.That((await ProcessNoticeAsync(processor, previous)).Status, Is.EqualTo(IntegrationEventStatus.Processed));
        var review = (await ledger.FindPaymentAsync(previous.ChargeId, "payment-1"))!;
        Assert.That(review.Status, Is.EqualTo(PaymentStatus.ReviewRequired));
        Assert.That(review.ReviewReason, Is.EqualTo("charge_replaced"));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.That((await ProcessNoticeAsync(processor, previous)).Status, Is.EqualTo(IntegrationEventStatus.Processed));

        Assert.That((await ledger.FindCurrentChargeAsync(previous.OrderId))?.ChargeId, Is.EqualTo(next.ChargeId));
        Assert.That((await ledger.FindChargeAsync(previous.ChargeId))?.Status, Is.EqualTo(ChargeStatus.Expired));
        Assert.That(await ledger.FindPaymentAsync(previous.ChargeId, "payment-1"), Is.EqualTo(review));
        Assert.That(await ReadEventItemAsync(ConfirmationKey(previous)), Is.Empty);
        Assert.That((await ReadEventItemAsync(ConfirmationKey(next)))["message_id"].S, Is.EqualTo(first));
        Assert.That(order.Calls, Is.EqualTo(1));
    }

    [Test]
    public async Task ProcessorReusesARecordedReviewWhenOsIsUnavailable()
    {
        var charge = await CreateChargeAsync();
        var provider = new StubProvider(Credit(charge));
        var order = new OrderStateReader(new("WaitingForDelivery", charge.QuoteVersion));
        var processor = new NotificationProcessor(events, provider, ledger, notifications, order, clock);

        Assert.That((await ProcessNoticeAsync(processor, charge)).Status, Is.EqualTo(IntegrationEventStatus.Processed));
        var original = (await ledger.FindPaymentAsync(charge.ChargeId, "payment-1"))!;
        Assert.That(original.Status, Is.EqualTo(PaymentStatus.ReviewRequired));

        order.Unavailable = true;
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.That((await ProcessNoticeAsync(processor, charge)).Status, Is.EqualTo(IntegrationEventStatus.Processed));
        Assert.That(await ledger.FindPaymentAsync(charge.ChargeId, "payment-1"), Is.EqualTo(original));
        Assert.That(await ReadEventItemAsync(ConfirmationKey(charge)), Is.Empty);
        Assert.That(order.Calls, Is.EqualTo(1));
    }

    private async Task<IntegrationEvent> ProcessNoticeAsync(NotificationProcessor processor, Charge charge)
    {
        var notice = Notice(charge.Provider.ResourceId!);
        await events.RegisterAsync(notice);
        await processor.ProcessAsync(notice.EventKey, default);
        return (await events.FindAsync(notice.EventKey))!;
    }

    private async Task<Charge> CreateChargeAsync()
    {
        var now = clock.GetUtcNow();
        var quote = new Quote(Guid.NewGuid(), 1, Guid.NewGuid(), now,
            [new(QuoteItemType.Service, Guid.NewGuid(), "Reparo", 1, 23.50m, 23.50m)]);
        Assert.That(await quotes.TryIssueAsync(quote, null, default), Is.True);
        Assert.That(await quotes.TryDecideAsync(quote.Decide(Guid.NewGuid(), QuoteDecisionType.Approve, null, now), default),
            Is.True);
        var charge = (await ledger.StartChargeAsync(new(quote.OrderId, quote.Version, quote.LockOperationId)))!;
        return (await ledger.RecordChargeOutcomeAsync(charge.ChargeId,
            new(ChargeStatus.Pending, $"resource-{charge.ChargeId:D}", "qr")))!;
    }

    private ProviderOrder Credit(Charge charge, string paymentId = "payment-1") =>
        new(charge.Provider.ResourceId!, charge.ChargeId.ToString("D"), "processed", charge.Amount, charge.Amount, charge.Currency,
            [new(paymentId, "processed", charge.Amount, charge.Currency, "accredited", ApprovedAt: clock.GetUtcNow())]);

    private async Task<NotificationLease> RegisterAndAcquireAsync(string resourceId, string provider = "mercado-pago")
    {
        var input = Notice(resourceId) with { Provider = provider };
        await events.RegisterAsync(input);
        return Lease((await events.TryAcquireAsync(input.EventKey, LeaseDuration))!);
    }

    private static ProviderNotification Notice(string resourceId)
    {
        var eventId = Guid.NewGuid().ToString("D");
        return new($"mercado-pago:event:{eventId}", "mercado-pago", eventId, "order", resourceId, "order.updated");
    }

    private static NotificationLease Lease(IntegrationEvent notification) =>
        new(notification.EventKey, notification.ProcessingToken!.Value);

    private static string ConfirmationKey(Charge charge) => $"outbox#charge#{charge.ChargeId:D}#payment-confirmed";

    private async Task<Dictionary<string, AttributeValue>> ReadEventItemAsync(string eventKey)
    {
        var response = await Client.GetItemAsync(EventsTable, IntegrationEventDocument.Key(eventKey), true);
        return response.Item ?? [];
    }

    private sealed class StubProvider(ProviderOrder response) : IPaymentProvider
    {
        public ProviderOrder Response { get; set; } = response;
        public bool Unavailable { get; set; }
        public int Calls { get; private set; }
        public string? LastResourceId { get; private set; }

        public Task<ProviderOrder> CreateAsync(ProviderChargeRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task RefundAsync(string resourceId, string idempotencyKey, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ProviderOrder> CancelAsync(string resourceId, string idempotencyKey, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ProviderOrder> GetAsync(string resourceId, CancellationToken cancellationToken)
        {
            Calls++;
            LastResourceId = resourceId;
            return Unavailable ? throw new HttpRequestException("Simulated downtime", null, System.Net.HttpStatusCode.ServiceUnavailable)
                : Task.FromResult(Response);
        }
    }

    private sealed class OrderStateReader(OrderPaymentState state) : IOrderPaymentState
    {
        public bool Unavailable { get; set; }
        public int Calls { get; private set; }

        public Task<OrderPaymentState?> ReadPaymentStateAsync(Guid orderId, CancellationToken cancellationToken)
        {
            Calls++;
            if (Unavailable)
                throw new HttpRequestException("OS indisponível no teste.", null, System.Net.HttpStatusCode.ServiceUnavailable);
            return Task.FromResult<OrderPaymentState?>(state);
        }
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
    }
}
