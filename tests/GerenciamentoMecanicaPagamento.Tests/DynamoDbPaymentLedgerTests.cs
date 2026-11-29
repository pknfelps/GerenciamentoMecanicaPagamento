using Amazon.DynamoDBv2.Model;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed class DynamoDbPaymentLedgerTests : DynamoDbLocalTests
{
    private readonly TestClock clock = new();
    private IQuoteStore quotes = null!;
    private IPaymentLedger ledger = null!;

    [OneTimeSetUp]
    public void BuildLedger()
    {
        quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
        ledger = new DynamoDbPaymentLedger(Client, quotes, clock,
            new(ChargesTable, OrderChargeStateTable, PaymentsTable, EventsTable, ChargesByOrder));
    }

    [Test]
    public async Task ConcurrentStartsReuseOneChargeWithTheApprovedQuoteAmount()
    {
        var request = await SeedQuoteAsync();
        var waiting = await SeedQuoteAsync(approved: false);
        Assert.That(await ledger.StartChargeAsync(waiting), Is.Null);
        Assert.That(await ledger.StartChargeAsync(request with { LockOperationId = Guid.NewGuid() }), Is.Null);

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => ledger.StartChargeAsync(request)));
        var original = results[0]!;
        var current = await ledger.FindCurrentChargeAsync(request.OrderId);
        var history = await ledger.ListChargesAsync(request.OrderId);
        var raw = await Client.GetItemAsync(ChargesTable, new() { ["charge_id"] = new() { S = original.ChargeId.ToString("D") } }, true);
        Assert.Multiple(() =>
        {
            Assert.That(results, Has.All.EqualTo(original));
            Assert.That(current, Is.EqualTo(original));
            Assert.That(history, Is.EqualTo(new[] { original }));
            Assert.That(original.Status, Is.EqualTo(ChargeStatus.Creating));
            Assert.That(original.Amount, Is.EqualTo(26.15m));
            Assert.That(original.Currency, Is.EqualTo("BRL"));
            Assert.That(original.QuoteVersion, Is.EqualTo(request.QuoteVersion));
            Assert.That(raw.Item["amount"].N, Is.EqualTo("26.15"));
        });
    }

    [TestCase(ChargeStatus.Expired)]
    [TestCase(ChargeStatus.Cancelled)]
    [TestCase(ChargeStatus.CreationFailed)]
    public async Task ReplacementRequiresUnpayableCurrentChargeAndKeepsInitialChargeForReplay(ChargeStatus unavailable)
    {
        var request = await SeedQuoteAsync();
        var initial = (await ledger.StartChargeAsync(request))!;
        var replace = new ReplaceChargeRequest(request.OrderId, initial.ChargeId, Guid.NewGuid(), true);
        var another = replace with { NewChargeId = Guid.NewGuid() };
        Assert.That(await ledger.ReplaceChargeAsync(replace), Is.Null);
        if (unavailable == ChargeStatus.CreationFailed)
            await ledger.RecordChargeOutcomeAsync(initial.ChargeId, new(unavailable, FailureCode: "pos_unavailable"));
        else
        {
            await ActivateAsync(initial, "order-1");
            Assert.That(await ledger.ReplaceChargeAsync(another), Is.Null);
            await ledger.RecordChargeOutcomeAsync(initial.ChargeId, new(unavailable, "order-1"));
        }

        Assert.That(await ledger.ReplaceChargeAsync(replace with { OrderAwaitingPayment = false }), Is.Null);
        clock.Advance();
        var candidates = await Task.WhenAll(ledger.ReplaceChargeAsync(replace), ledger.ReplaceChargeAsync(another));
        var winner = candidates.First(charge => charge is not null)!;
        var history = await ledger.ListChargesAsync(request.OrderId);
        var replayInitial = await ledger.StartChargeAsync(request);
        var replayReplacement = await ledger.ReplaceChargeAsync(replace with { NewChargeId = winner.ChargeId, OrderAwaitingPayment = false });
        Assert.Multiple(() =>
        {
            Assert.That(candidates.Count(charge => charge is not null), Is.EqualTo(1));
            Assert.That(history.Select(charge => charge.ChargeId), Is.EqualTo(new[] { winner.ChargeId, initial.ChargeId }));
            Assert.That(replayInitial!.ChargeId, Is.EqualTo(initial.ChargeId));
            Assert.That(replayInitial.Status, Is.EqualTo(unavailable));
            Assert.That(replayInitial.CreationFailureCode, Is.EqualTo(unavailable == ChargeStatus.CreationFailed ? "pos_unavailable" : null));
            Assert.That(replayReplacement, Is.EqualTo(winner));
            Assert.That(winner.ReplacesChargeId, Is.EqualTo(initial.ChargeId));
            Assert.That(winner.Amount, Is.EqualTo(initial.Amount));
            Assert.That(winner.Currency, Is.EqualTo(initial.Currency));
        });
        Assert.That(await ledger.FindCurrentChargeAsync(request.OrderId), Is.EqualTo(winner));
        Assert.That(await ledger.FindChargeAsync(winner.ChargeId), Is.EqualTo(winner));
    }

    [Test]
    public async Task QueriesAttemptsByChargeAndPaymentIdAndPreservesTerminalObservations()
    {
        var charge = await CreatePendingAsync();
        var pending = new ProviderTransaction("txn-1", "created", charge.Amount, charge.Currency, Method: "pix");
        await ledger.RecordAttemptAsync(charge.ChargeId, charge.Provider.ResourceId!, pending, PaymentStatus.Pending);
        var rejected = await ledger.RecordAttemptAsync(charge.ChargeId, charge.Provider.ResourceId!,
            pending with { Status = "rejected" }, PaymentStatus.Rejected);
        var replay = await ledger.RecordAttemptAsync(charge.ChargeId, charge.Provider.ResourceId!, pending, PaymentStatus.Pending);
        var expired = await ledger.RecordAttemptAsync(charge.ChargeId, charge.Provider.ResourceId!,
            pending with { PaymentId = "txn-2", Status = "expired" }, PaymentStatus.Expired);
        var stored = await ledger.FindPaymentAsync(charge.ChargeId, "txn-1");
        var results = await ledger.ListPaymentsAsync(charge.ChargeId);
        Assert.Multiple(() =>
        {
            Assert.That(rejected!.Status, Is.EqualTo(PaymentStatus.Rejected));
            Assert.That(stored, Is.EqualTo(rejected));
            Assert.That(replay, Is.EqualTo(rejected));
            Assert.That(expired!.Status, Is.EqualTo(PaymentStatus.Expired));
            Assert.That(results, Is.EquivalentTo(new[] { rejected, expired }));
        });
        Assert.That(await ledger.FindPaymentAsync(Guid.NewGuid(), "txn-1"), Is.Null);
        Assert.That(await ledger.FindPaymentAsync(charge.ChargeId, "another"), Is.Null);
        Assert.That(await ledger.RecordAttemptAsync(charge.ChargeId, "wrong-order", pending, PaymentStatus.Pending), Is.Null);
    }

    [Test]
    public async Task SameCreditReplaysAndAdditionalCreditCannotReplaceTheFirstSettlement()
    {
        var charge = await CreatePendingAsync();
        var order = Credited(charge, "first");
        var credit = order.Transactions.Single();
        var waiting = await ledger.RecordAttemptAsync(charge.ChargeId, order.ResourceId,
            credit with { Status = "created", StatusDetail = null }, PaymentStatus.Pending);
        clock.Advance();
        var candidate = await Task.WhenAll(
            ledger.RecordCreditAsync(charge.ChargeId, order, "first", true),
            ledger.RecordCreditAsync(charge.ChargeId, Credited(charge, "second"), "second", true));
        var confirmed = candidate.Single(payment => payment!.Status == PaymentStatus.Approved)!;
        var reviewed = candidate.Single(payment => payment!.Status == PaymentStatus.ReviewRequired)!;
        var eventBefore = await GetConfirmationAsync(charge.ChargeId);
        var replay = await ledger.RecordCreditAsync(charge.ChargeId, Credited(charge, confirmed.ProviderPaymentId),
            confirmed.ProviderPaymentId, false);
        var paid = await ledger.FindCurrentChargeAsync(charge.OrderId);
        var eventAfter = await GetConfirmationAsync(charge.ChargeId);
        Assert.Multiple(() =>
        {
            Assert.That(waiting!.Status, Is.EqualTo(PaymentStatus.Pending));
            Assert.That(reviewed.ReviewReason, Is.EqualTo("additional_credit"));
            Assert.That(replay, Is.EqualTo(confirmed));
            Assert.That(paid!.Status, Is.EqualTo(ChargeStatus.Paid));
            Assert.That(paid.ConfirmedPaymentId, Is.EqualTo(confirmed.ProviderPaymentId));
            Assert.That(paid.PaidAt, Is.EqualTo(confirmed.ApprovedAt));
            Assert.That(eventAfter["message_id"].S, Is.EqualTo(eventBefore["message_id"].S));
            Assert.That(eventAfter["message"].M["message_type"].S, Is.EqualTo("PaymentConfirmed"));
            Assert.That(eventAfter["message"].M["quote_version"].N, Is.EqualTo("1"));
            Assert.That(eventAfter["message"].M["order_id"].S, Is.EqualTo(charge.OrderId.ToString("D")));
            Assert.That(eventAfter["destination"].S, Is.EqualTo("OS"));
        });
        Assert.That(await ledger.PrepareVerifiedRefundAsync(charge.ChargeId, reviewed.ProviderPaymentId), Is.Null);
        Assert.That(await ledger.ReplaceChargeAsync(new(charge.OrderId, charge.ChargeId, Guid.NewGuid(), true)), Is.Null);
    }

    [Test]
    public async Task ConcurrentReplaysForTheSameCreditKeepOnePaymentAndOneEvent()
    {
        var charge = await CreatePendingAsync();
        var order = Credited(charge, "same-txn");
        var attempts = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => ledger.RecordCreditAsync(charge.ChargeId, order, "same-txn", true)));
        var confirmed = attempts[0]!;
        var stored = await ledger.ListPaymentsAsync(charge.ChargeId);
        var outbox = await GetConfirmationAsync(charge.ChargeId);
        Assert.Multiple(() =>
        {
            Assert.That(confirmed.Status, Is.EqualTo(PaymentStatus.Approved));
            Assert.That(attempts, Has.All.EqualTo(confirmed));
            Assert.That(stored, Is.EqualTo(new[] { confirmed }));
            Assert.That(outbox["message"].M["confirmed_at"].S, Is.EqualTo(confirmed.ApprovedAt!.Value.UtcDateTime.ToString("O")));
        });
        Assert.That(await ledger.RecordChargeOutcomeAsync(charge.ChargeId, new(ChargeStatus.Expired, order.ResourceId)), Is.Null);
    }

    [Test]
    public async Task UncertainCreationRetainsKnownProviderResourceAndCanRecordItsCredit()
    {
        var request = await SeedQuoteAsync();
        var initial = (await ledger.StartChargeAsync(request))!;
        var linked = (await ledger.RecordChargeOutcomeAsync(initial.ChargeId,
            new(ChargeStatus.Creating, "provider-created")))!;
        var replay = await ledger.StartChargeAsync(request);
        Assert.That(replay, Is.EqualTo(linked));
        Assert.That(replay!.Status, Is.EqualTo(ChargeStatus.Creating));
        Assert.That(await ledger.RecordChargeOutcomeAsync(initial.ChargeId,
            new(ChargeStatus.Creating, "unexpected-resource")), Is.Null);

        var result = await ledger.RecordCreditAsync(linked.ChargeId, Credited(linked, "credit"), "credit", true);
        Assert.That(result!.Status, Is.EqualTo(PaymentStatus.Approved));
        Assert.That((await ledger.FindCurrentChargeAsync(request.OrderId))!.ConfirmedPaymentId, Is.EqualTo("credit"));
    }

    [TestCase("amount")]
    [TestCase("paid_amount")]
    [TestCase("currency")]
    [TestCase("transaction_amount")]
    [TestCase("order_status")]
    [TestCase("external_reference")]
    [TestCase("resource_id")]
    [TestCase("accreditation")]
    public async Task DivergentCreditsCannotSettleACharge(string mismatch)
    {
        var charge = await CreatePendingAsync();
        var credited = Credited(charge, "txn");
        var order = mismatch switch
        {
            "amount" => credited with { TotalAmount = 1m },
            "paid_amount" => credited with { PaidAmount = 1m },
            "transaction_amount" => credited with { Transactions = [credited.Transactions[0] with { Amount = 1m }] },
            "currency" => credited with { Currency = "USD" },
            "order_status" => credited with { Status = "created" },
            "external_reference" => credited with { ExternalReference = Guid.NewGuid().ToString("D") },
            "resource_id" => credited with { ResourceId = "another-order" },
            "accreditation" => credited with { Transactions = [credited.Transactions[0] with { StatusDetail = "pending" }] },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch))
        };
        var result = await ledger.RecordCreditAsync(charge.ChargeId, order, "txn", true);
        if (mismatch is "amount" or "paid_amount" or "currency" or "transaction_amount")
        {
            Assert.That(result!.Status, Is.EqualTo(PaymentStatus.ReviewRequired));
            Assert.That(result.ReviewReason, Is.EqualTo("amount_or_currency_mismatch"));
        }
        else
            Assert.That(result, Is.Null);

        Assert.That(await ledger.FindChargeAsync(charge.ChargeId), Is.EqualTo(charge));
        Assert.That(await GetConfirmationAsync(charge.ChargeId), Is.Empty);
    }

    [TestCase(ChargeStatus.Expired)]
    [TestCase(ChargeStatus.Cancelled)]
    public async Task CreditsOnAnUnavailableCurrentChargeCanSettleWhileTheOrderWaitsForPayment(ChargeStatus unavailable)
    {
        var charge = await CreatePendingAsync();
        await ledger.RecordChargeOutcomeAsync(charge.ChargeId, new(unavailable, charge.Provider.ResourceId));
        var held = await ledger.RecordCreditAsync(charge.ChargeId, Credited(charge, "txn-held"), "txn-held", false);
        var result = await ledger.RecordCreditAsync(charge.ChargeId, Credited(charge, "txn-late"), "txn-late", true);
        Assert.Multiple(() =>
        {
            Assert.That(held!.Status, Is.EqualTo(PaymentStatus.ReviewRequired));
            Assert.That(held.ReviewReason, Is.EqualTo("order_not_awaiting_payment"));
            Assert.That(result!.Status, Is.EqualTo(PaymentStatus.Approved));
        });
        Assert.That((await ledger.FindCurrentChargeAsync(charge.OrderId))!.ConfirmedPaymentId, Is.EqualTo("txn-late"));
    }

    [Test]
    public async Task ReplacementAndLateSettlementCannotBothWin()
    {
        var charge = await CreatePendingAsync();
        await ledger.RecordChargeOutcomeAsync(charge.ChargeId, new(ChargeStatus.Expired, charge.Provider.ResourceId));
        var replacing = ledger.ReplaceChargeAsync(new(charge.OrderId, charge.ChargeId, Guid.NewGuid(), true));
        var confirming = ledger.RecordCreditAsync(charge.ChargeId, Credited(charge, "late"), "late", true);
        await Task.WhenAll(replacing, confirming);
        var replacement = await replacing;
        var attempt = (await confirming)!;
        var current = (await ledger.FindCurrentChargeAsync(charge.OrderId))!;
        var outbox = await GetConfirmationAsync(charge.ChargeId);
        if (replacement is null)
        {
            Assert.That(attempt.Status, Is.EqualTo(PaymentStatus.Approved));
            Assert.That(current.ChargeId, Is.EqualTo(charge.ChargeId));
            Assert.That(outbox, Is.Not.Empty);
        }
        else
        {
            Assert.That(attempt.Status, Is.EqualTo(PaymentStatus.ReviewRequired));
            Assert.That(attempt.ReviewReason, Is.EqualTo("charge_replaced"));
            Assert.That(current.ChargeId, Is.EqualTo(replacement.ChargeId));
            Assert.That(outbox, Is.Empty);
        }
    }

    [Test]
    public async Task OutboxFailureLeavesTheChargeAndAttemptUnchanged()
    {
        var charge = await CreatePendingAsync();
        var order = Credited(charge, "txn");
        var prior = await ledger.RecordAttemptAsync(charge.ChargeId, order.ResourceId,
            order.Transactions[0] with { Status = "created", StatusDetail = null }, PaymentStatus.Pending);
        var key = ConfirmationKey(charge.ChargeId);
        await Client.PutItemAsync(EventsTable, key);
        var failure = Assert.ThrowsAsync<TransactionCanceledException>(() =>
            ledger.RecordCreditAsync(charge.ChargeId, order, "txn", true));

        Assert.That(failure!.CancellationReasons[^1].Code, Is.EqualTo("ConditionalCheckFailed"));
        Assert.That(await ledger.FindCurrentChargeAsync(charge.OrderId), Is.EqualTo(charge));
        Assert.That(await ledger.FindPaymentAsync(charge.ChargeId, "txn"), Is.EqualTo(prior));

        await Client.DeleteItemAsync(EventsTable, key);
        var result = await ledger.RecordCreditAsync(charge.ChargeId, order, "txn", true);
        Assert.That(result!.Status, Is.EqualTo(PaymentStatus.Approved));
        Assert.That(result.CreatedAt, Is.EqualTo(prior!.CreatedAt));
        Assert.That((await ledger.FindCurrentChargeAsync(charge.OrderId))!.Status, Is.EqualTo(ChargeStatus.Paid));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task RefundOnlyTargetsASeparateProviderOrderAndPreservesTheOriginalSettlement(bool distinctOrders)
    {
        var charge = await CreatePendingAsync();
        await ledger.RecordChargeOutcomeAsync(charge.ChargeId, new(ChargeStatus.Expired, charge.Provider.ResourceId));
        var replacement = (await ledger.ReplaceChargeAsync(new(charge.OrderId, charge.ChargeId, Guid.NewGuid(), true)))!;
        var pending = await ActivateAsync(replacement, distinctOrders ? "replacement-order" : charge.Provider.ResourceId!);
        var review = await ledger.RecordCreditAsync(charge.ChargeId, Credited(charge, "excess"), "excess", true);
        Assert.That(review!.ReviewReason, Is.EqualTo("charge_replaced"));
        Assert.That(await ledger.PrepareVerifiedRefundAsync(charge.ChargeId, "excess"), Is.Null);
        await ledger.RecordCreditAsync(pending.ChargeId, Credited(pending, "settled"), "settled", true);

        if (!distinctOrders)
        {
            Assert.That(await ledger.PrepareVerifiedRefundAsync(charge.ChargeId, "excess"), Is.Null);
            return;
        }

        var requests = await Task.WhenAll(ledger.PrepareVerifiedRefundAsync(charge.ChargeId, "excess"),
            ledger.PrepareVerifiedRefundAsync(charge.ChargeId, "excess"));
        var planned = requests[0]!.Refund!;
        Assert.That(requests[1]!.Refund, Is.EqualTo(planned));
        Assert.That(await ledger.ConfirmRefundAsync(charge.ChargeId, planned.OperationId, charge.Provider.ResourceId!, "refund-1", 1m), Is.Null);
        Assert.That(await ledger.ConfirmRefundAsync(charge.ChargeId, planned.OperationId, pending.Provider.ResourceId!, "refund-1", planned.Amount), Is.Null);
        var result = await ledger.ConfirmRefundAsync(charge.ChargeId, planned.OperationId, charge.Provider.ResourceId!, "refund-1", planned.Amount);
        var replay = await ledger.ConfirmRefundAsync(charge.ChargeId, planned.OperationId, charge.Provider.ResourceId!, "refund-1", planned.Amount);
        var refunded = await ledger.FindPaymentAsync(charge.ChargeId, "excess");
        var settled = await ledger.FindCurrentChargeAsync(charge.OrderId);
        Assert.Multiple(() =>
        {
            Assert.That(result!.Status, Is.EqualTo(ChargeStatus.Refunded));
            Assert.That(result.Refund!.ProviderRefundId, Is.EqualTo("refund-1"));
            Assert.That(replay, Is.EqualTo(result));
            Assert.That(refunded!.Status, Is.EqualTo(PaymentStatus.Refunded));
            Assert.That(settled!.Status, Is.EqualTo(ChargeStatus.Paid));
            Assert.That(settled.ConfirmedPaymentId, Is.EqualTo("settled"));
        });
        Assert.That(await GetConfirmationAsync(charge.ChargeId), Is.Empty);
    }

    private async Task<StartChargeRequest> SeedQuoteAsync(bool approved = true)
    {
        var request = new StartChargeRequest(Guid.NewGuid(), 1, Guid.NewGuid());
        var quote = new Quote(request.OrderId, request.QuoteVersion, request.LockOperationId, clock.GetUtcNow(),
            [new(QuoteItemType.Service, Guid.NewGuid(), "Diagnóstico", 1, 26.15m, 26.15m)]);
        Assert.That(await quotes.TryIssueAsync(quote, null, default), Is.True);
        if (approved)
            Assert.That(await quotes.TryDecideAsync(quote.Decide(Guid.NewGuid(), QuoteDecisionType.Approve, null, clock.GetUtcNow()), default),
                Is.True);
        return request;
    }

    private async Task<Charge> CreatePendingAsync()
    {
        var request = await SeedQuoteAsync();
        var charge = (await ledger.StartChargeAsync(request))!;
        return await ActivateAsync(charge, $"provider-{charge.ChargeId:D}");
    }

    private async Task<Charge> ActivateAsync(Charge charge, string resourceId) =>
        (await ledger.RecordChargeOutcomeAsync(charge.ChargeId, new(ChargeStatus.Pending, resourceId, "qr-data")))!;

    private ProviderOrder Credited(Charge charge, string paymentId) =>
        new(charge.Provider.ResourceId!, charge.ChargeId.ToString("D"), "processed", charge.Amount, charge.Amount, charge.Currency,
            [new(paymentId, "processed", charge.Amount, charge.Currency, "accredited", "pix", clock.GetUtcNow())]);

    private async Task<Dictionary<string, AttributeValue>> GetConfirmationAsync(Guid chargeId)
    {
        var response = await Client.GetItemAsync(EventsTable, ConfirmationKey(chargeId), true);
        return response.Item ?? [];
    }

    private static Dictionary<string, AttributeValue> ConfirmationKey(Guid chargeId) => new()
    {
        ["event_key"] = new() { S = $"outbox#charge#{chargeId:D}#payment-confirmed" }
    };

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance() => now = now.AddMinutes(1);
    }
}
