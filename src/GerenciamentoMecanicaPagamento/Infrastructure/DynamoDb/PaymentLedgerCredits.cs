using Amazon.DynamoDBv2.Model;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using static GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb.DynamoDbAttributes;

namespace GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

internal sealed partial class DynamoDbPaymentLedger
{
    public async Task<Payment?> RecordAttemptAsync(Guid chargeId, string providerResourceId, ProviderTransaction attempt,
        PaymentStatus status, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(providerResourceId) || !IsNonCreditAttempt(attempt, status))
            return null;

        for (var retry = 0; retry < MaxAttempts; retry++)
        {
            var stored = await LoadChargeAsync(chargeId, cancellationToken);
            if (stored is not { } charge || charge.Value.Provider.ResourceId != providerResourceId)
                return null;

            var existing = await LoadPaymentAsync(chargeId, attempt.PaymentId, cancellationToken);
            if (existing is { } prior && !ShouldRecordAttempt(prior.Value, status))
                return prior.Value;

            var payment = BuildPayment(charge.Value, attempt, status, existing?.Value);
            if (await CommitAsync([CheckCharge(charge), PutPayment(payment, existing?.Revision)], cancellationToken))
                return payment;
        }

        throw ConcurrentChange();
    }

    private async Task AddAttemptWriteAsync(List<TransactWriteItem> writes, Charge charge, ObservedPaymentAttempt attempt,
        CancellationToken cancellationToken)
    {
        var existing = await LoadPaymentAsync(charge.ChargeId, attempt.Transaction.PaymentId, cancellationToken);
        if (ShouldRecordAttempt(existing?.Value, attempt.Status))
        {
            var payment = BuildPayment(charge, attempt.Transaction, attempt.Status, existing?.Value);
            writes.Add(PutPayment(payment, existing?.Revision));
        }
    }

    private static bool IsNonCreditAttempt(ProviderTransaction attempt, PaymentStatus status) =>
        !string.IsNullOrWhiteSpace(attempt.PaymentId) &&
        status is (PaymentStatus.Pending or PaymentStatus.Rejected or PaymentStatus.Expired or PaymentStatus.Cancelled);

    private static bool ShouldRecordAttempt(Payment? existing, PaymentStatus status) =>
        existing is null || existing.Status == PaymentStatus.Pending && status != PaymentStatus.Pending;

    public Task<Payment?> RecordCreditAsync(Guid chargeId, ProviderOrder order, string providerPaymentId,
        bool orderAwaitingPayment, CancellationToken cancellationToken = default) =>
        RecordCreditCoreAsync(null, chargeId, order, providerPaymentId, orderAwaitingPayment, cancellationToken);

    public Task<Payment?> RecordCreditAsync(NotificationLease lease, Guid chargeId, ProviderOrder order, string providerPaymentId,
        bool orderAwaitingPayment, CancellationToken cancellationToken = default) =>
        RecordCreditCoreAsync(lease, chargeId, order, providerPaymentId, orderAwaitingPayment, cancellationToken);

    private async Task<Payment?> RecordCreditCoreAsync(NotificationLease? lease, Guid chargeId, ProviderOrder order,
        string providerPaymentId, bool orderAwaitingPayment, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(order.ResourceId) || string.IsNullOrWhiteSpace(providerPaymentId) ||
            !Guid.TryParse(order.ExternalReference, out var referencedChargeId) || chargeId != referencedChargeId ||
            order.Status != "processed")
            return null;

        var matching = order.Transactions.Where(item => item.PaymentId == providerPaymentId).Take(2).ToArray();
        if (matching.Length != 1 || matching[0] is not { Status: "processed", StatusDetail: "accredited" } credit)
            return null;

        for (var retry = 0; retry < MaxAttempts; retry++)
        {
            var stored = await LoadChargeAsync(chargeId, cancellationToken);
            if (stored is not { } charge || charge.Value.Provider.ResourceId != order.ResourceId)
                return null;

            var existing = await LoadPaymentAsync(chargeId, credit.PaymentId, cancellationToken);
            if (existing?.Value is { HasRecordedCredit: true } prior)
            {
                if (lease is null)
                    return prior;
                var replay = await CommitObservationAsync([CheckCharge(charge)], lease, charge.Value, cancellationToken,
                    NotificationError(charge.Value, order, credit, prior.ReviewReason));
                if (replay == ObservationWrite.Committed)
                    return prior;
                if (replay == ObservationWrite.LeaseLost)
                    return null;
                continue;
            }

            var state = await LoadStateAsync(charge.Value.OrderId, cancellationToken) ??
                throw new InvalidOperationException("A OS da cobrança não tem um registro de cobrança vigente.");
            var reason = ReviewReason(charge.Value, state.CurrentChargeId, order, credit, orderAwaitingPayment);
            var payment = BuildPayment(charge.Value, credit,
                reason is null ? PaymentStatus.Approved : PaymentStatus.ReviewRequired, existing?.Value, reason);
            var guard = CheckCurrent(charge.Value.OrderId, state.CurrentChargeId);
            var save = PutPayment(payment, existing?.Revision);
            if (reason is not null)
            {
                var review = await CommitObservationAsync([guard, CheckCharge(charge), save], lease, charge.Value,
                    cancellationToken, NotificationError(charge.Value, order, credit, reason));
                if (review == ObservationWrite.Committed)
                    return payment;
                if (review == ObservationWrite.LeaseLost)
                    return null;
                continue;
            }

            var paid = charge.Value with
            {
                Status = ChargeStatus.Paid,
                PaidAt = payment.ApprovedAt,
                ConfirmedPaymentId = payment.ProviderPaymentId,
                UpdatedAt = payment.UpdatedAt
            };
            var confirmed = await CommitObservationAsync([guard, PutCharge(paid, charge.Revision), save], lease,
                paid, cancellationToken, outbox: PaymentConfirmed(paid));
            if (confirmed == ObservationWrite.Committed)
                return payment;
            if (confirmed == ObservationWrite.LeaseLost)
                return null;
        }

        throw ConcurrentChange();
    }

    public async Task<bool> RecordCreditsForReviewAsync(NotificationLease lease, Guid chargeId, ProviderOrder order,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(order.ResourceId) ||
            !Guid.TryParse(order.ExternalReference, out var reference) || reference != chargeId ||
            order.Status != "processed" || order.ReadAccreditedCredits() is not { Length: >= 2 and <= ProviderOrder.MaxReviewCredits } credits)
            return false;

        for (var retry = 0; retry < MaxAttempts; retry++)
        {
            var stored = await LoadChargeAsync(chargeId, cancellationToken);
            if (stored is not { } charge || charge.Value.Provider.ResourceId != order.ResourceId)
                return false;

            var state = await LoadStateAsync(charge.Value.OrderId, cancellationToken) ??
                throw new InvalidOperationException("A OS da cobrança não tem um registro de cobrança vigente.");
            var reason = ReviewReasonAfterSettlementOrReplacement(charge.Value, state.CurrentChargeId);
            var writes = new List<TransactWriteItem> { CheckCurrent(charge.Value.OrderId, state.CurrentChargeId), CheckCharge(charge) };

            var previous = await Task.WhenAll(credits.Select(credit => LoadPaymentAsync(chargeId, credit.PaymentId, cancellationToken)));
            for (var index = 0; index < credits.Length; index++)
            {
                var existing = previous[index];
                if (existing?.Value.HasRecordedCredit == true)
                    continue;

                var payment = BuildPayment(charge.Value, credits[index], PaymentStatus.ReviewRequired, existing?.Value,
                    reason ?? "ambiguous_provider_credit");
                writes.Add(PutPayment(payment, existing?.Revision));
            }

            var validAmounts = order.PaidAmount / credits.Length == charge.Value.Amount &&
                credits.All(credit => order.MatchesIndividualCredit(credit, charge.Value.Amount, charge.Value.Currency));
            var error = reason is null ? "ambiguous_provider_credit" : null;
            if (!validAmounts)
                error = "amount_or_currency_mismatch";
            switch (await CommitObservationAsync(writes, lease, charge.Value, cancellationToken, error))
            {
                case ObservationWrite.Committed:
                    return true;
                case ObservationWrite.LeaseLost:
                    return false;
            }
        }

        throw ConcurrentChange();
    }

    private static string? NotificationError(Charge charge, ProviderOrder order, ProviderTransaction credit, string? reviewReason) =>
        reviewReason == "amount_or_currency_mismatch" || !order.MatchesAccreditedPayment(credit, charge.Amount, charge.Currency)
            ? "amount_or_currency_mismatch" : null;

    private Payment BuildPayment(Charge charge, ProviderTransaction attempt, PaymentStatus status, Payment? existing, string? reason = null)
    {
        var now = clock.GetUtcNow();
        var approvedAt = status is PaymentStatus.Approved or PaymentStatus.ReviewRequired ? attempt.ApprovedAt ?? now : attempt.ApprovedAt;
        return new(charge.ChargeId, attempt.PaymentId, attempt.Amount, attempt.Currency, status, existing?.CreatedAt ?? now,
            now, now, new(charge.Provider.Name, attempt.Status, attempt.StatusDetail), attempt.Method, approvedAt, reason);
    }

    private static string? ReviewReason(Charge charge, Guid current, ProviderOrder order, ProviderTransaction credit, bool awaiting)
    {
        if (ReviewReasonAfterSettlementOrReplacement(charge, current) is { } prior)
            return prior;
        if (!order.MatchesAccreditedPayment(credit, charge.Amount, charge.Currency))
            return "amount_or_currency_mismatch";
        if (!awaiting)
            return "order_not_awaiting_payment";
        return charge.Status is ChargeStatus.Creating or ChargeStatus.Pending or ChargeStatus.Expired or ChargeStatus.Cancelled
            ? null : "charge_not_payable";
    }

    private static string? ReviewReasonAfterSettlementOrReplacement(Charge charge, Guid current) =>
        charge.ChargeId != current ? "charge_replaced" : charge.ConfirmedPaymentId is not null ? "additional_credit" : null;

    private TransactWriteItem PaymentConfirmed(Charge paid)
    {
        var confirmedAt = paid.PaidAt!.Value;
        return DynamoDbOutbox.Pending(tables.Events, $"outbox#charge#{paid.ChargeId:D}#payment-confirmed", "OS", confirmedAt,
            new()
            {
                ["message_type"] = Text("PaymentConfirmed"),
                ["schema_version"] = Number(1),
                ["order_id"] = Id(paid.OrderId),
                ["quote_version"] = Number(paid.QuoteVersion),
                ["charge_id"] = Id(paid.ChargeId),
                ["confirmed_at"] = Timestamp(confirmedAt)
            });
    }

    public async Task<Charge?> PrepareVerifiedRefundAsync(Guid chargeId, string providerPaymentId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(providerPaymentId))
            return null;

        for (var retry = 0; retry < MaxAttempts; retry++)
        {
            var stored = await LoadChargeAsync(chargeId, cancellationToken);
            if (stored is not { } charge || charge.Value.Provider.ResourceId is null || charge.Value.ConfirmedPaymentId is not null)
                return null;
            if (charge.Value.Refund is { } existing)
                return existing.ProviderPaymentId == providerPaymentId ? charge.Value : null;

            var payment = await LoadPaymentAsync(chargeId, providerPaymentId, cancellationToken);
            var pointer = await LoadStateAsync(charge.Value.OrderId, cancellationToken);
            if (payment is not { } review || review.Value is not { Status: PaymentStatus.ReviewRequired } excess || pointer is null ||
                pointer.CurrentChargeId == chargeId || excess.Amount != charge.Value.Amount || excess.Currency != charge.Value.Currency)
                return null;

            var original = await LoadChargeAsync(pointer.CurrentChargeId, cancellationToken);
            if (original is not { } settled || settled.Value is not { Status: ChargeStatus.Paid, ConfirmedPaymentId: not null } ||
                settled.Value.Provider.ResourceId is null || settled.Value.Provider.ResourceId == charge.Value.Provider.ResourceId ||
                settled.Value.ConfirmedPaymentId == providerPaymentId || settled.Value.QuoteVersion != charge.Value.QuoteVersion)
                return null;

            var now = clock.GetUtcNow();
            var update = charge.Value with { UpdatedAt = now, Refund = new(Guid.NewGuid(), providerPaymentId, excess.Amount, now) };
            var checkReview = Check(tables.Payments, FinancialDocuments.PaymentKey(chargeId, providerPaymentId), "revision = :revision",
                new() { [":revision"] = Number(review.Revision) });
            if (await CommitAsync([CheckCurrent(charge.Value.OrderId, settled.Value.ChargeId), CheckCharge(settled), checkReview,
                PutCharge(update, charge.Revision)], cancellationToken))
                return update;
        }

        throw ConcurrentChange();
    }

    public Task<Charge?> ConfirmRefundAsync(Guid chargeId, Guid operationId, string providerResourceId,
        string refundId, decimal amount, CancellationToken cancellationToken = default) =>
        ConfirmRefundCoreAsync(null, chargeId, operationId, providerResourceId, refundId, amount, cancellationToken);

    public Task<Charge?> ConfirmRefundAsync(NotificationLease lease, Guid chargeId, Guid operationId, string providerResourceId,
        string refundId, decimal amount, CancellationToken cancellationToken = default) =>
        ConfirmRefundCoreAsync(lease, chargeId, operationId, providerResourceId, refundId, amount, cancellationToken);

    private async Task<Charge?> ConfirmRefundCoreAsync(NotificationLease? lease, Guid chargeId, Guid operationId,
        string providerResourceId, string refundId, decimal amount, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(providerResourceId) || string.IsNullOrWhiteSpace(refundId))
            return null;

        for (var retry = 0; retry < MaxAttempts; retry++)
        {
            var stored = await LoadChargeAsync(chargeId, cancellationToken);
            if (stored is not { } charge || charge.Value.Refund is not { } refund || refund.OperationId != operationId ||
                charge.Value.Provider.ResourceId != providerResourceId || refund.Amount != amount)
                return null;
            if (refund.ProviderRefundId is not null)
            {
                if (refund.ProviderRefundId != refundId)
                    return null;
                if (lease is null)
                    return charge.Value;
                var replay = await CommitObservationAsync([CheckCharge(charge)], lease, charge.Value, cancellationToken);
                if (replay == ObservationWrite.Committed)
                    return charge.Value;
                if (replay == ObservationWrite.LeaseLost)
                    return null;
                continue;
            }

            var payment = await LoadPaymentAsync(chargeId, refund.ProviderPaymentId, cancellationToken);
            if (payment is not { } excess || excess.Value.Status != PaymentStatus.ReviewRequired)
                return null;

            var now = clock.GetUtcNow();
            var update = charge.Value with
            {
                Status = ChargeStatus.Refunded,
                UpdatedAt = now,
                Refund = refund with { ProviderRefundId = refundId, ConfirmedAt = now }
            };
            var refunded = excess.Value with { Status = PaymentStatus.Refunded, UpdatedAt = now, VerifiedAt = now };
            var result = await CommitObservationAsync([PutCharge(update, charge.Revision), PutPayment(refunded, excess.Revision)],
                lease, update, cancellationToken);
            if (result == ObservationWrite.Committed)
                return update;
            if (result == ObservationWrite.LeaseLost)
                return null;
        }

        throw ConcurrentChange();
    }
}
