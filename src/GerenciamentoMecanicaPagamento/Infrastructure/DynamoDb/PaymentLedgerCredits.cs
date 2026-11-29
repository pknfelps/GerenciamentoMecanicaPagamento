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
        if (string.IsNullOrWhiteSpace(attempt.PaymentId) || string.IsNullOrWhiteSpace(providerResourceId) ||
            status is not (PaymentStatus.Pending or PaymentStatus.Rejected or PaymentStatus.Expired or PaymentStatus.Cancelled))
            return null;

        for (var retry = 0; retry < MaxAttempts; retry++)
        {
            var stored = await LoadChargeAsync(chargeId, cancellationToken);
            if (stored is not { } charge || charge.Value.Provider.ResourceId != providerResourceId)
                return null;

            var existing = await LoadPaymentAsync(chargeId, attempt.PaymentId, cancellationToken);
            if (existing is { } prior && (prior.Value.Status != PaymentStatus.Pending || status == PaymentStatus.Pending))
                return prior.Value;

            var payment = BuildPayment(charge.Value, attempt, status, existing?.Value);
            if (await CommitAsync([CheckCharge(charge), PutPayment(payment, existing?.Revision)], cancellationToken))
                return payment;
        }

        throw ConcurrentChange();
    }

    public async Task<Payment?> RecordCreditAsync(Guid chargeId, ProviderOrder order, string providerPaymentId,
        bool orderAwaitingPayment, CancellationToken cancellationToken = default)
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
            if (existing?.Value is { Status: PaymentStatus.Approved or PaymentStatus.ReviewRequired or PaymentStatus.Refunded } prior)
                return prior;

            var state = await LoadStateAsync(charge.Value.OrderId, cancellationToken) ??
                throw new InvalidOperationException("A OS da cobrança não tem um registro de cobrança vigente.");
            var reason = ReviewReason(charge.Value, state.CurrentChargeId, order, credit, orderAwaitingPayment);
            var payment = BuildPayment(charge.Value, credit,
                reason is null ? PaymentStatus.Approved : PaymentStatus.ReviewRequired, existing?.Value, reason);
            var guard = CheckCurrent(charge.Value.OrderId, state.CurrentChargeId);
            var save = PutPayment(payment, existing?.Revision);
            if (reason is not null)
            {
                if (await CommitAsync([guard, CheckCharge(charge), save], cancellationToken))
                    return payment;
                continue;
            }

            var paid = charge.Value with
            {
                Status = ChargeStatus.Paid,
                PaidAt = payment.ApprovedAt,
                ConfirmedPaymentId = payment.ProviderPaymentId,
                UpdatedAt = payment.UpdatedAt
            };
            if (await CommitAsync([guard, PutCharge(paid, charge.Revision), save, PaymentConfirmed(paid)],
                cancellationToken, includesOutbox: true))
                return payment;
        }

        throw ConcurrentChange();
    }

    private Payment BuildPayment(Charge charge, ProviderTransaction attempt, PaymentStatus status, Payment? existing, string? reason = null)
    {
        var now = clock.GetUtcNow();
        var approvedAt = status is PaymentStatus.Approved or PaymentStatus.ReviewRequired ? attempt.ApprovedAt ?? now : attempt.ApprovedAt;
        return new(charge.ChargeId, attempt.PaymentId, attempt.Amount, attempt.Currency, status, existing?.CreatedAt ?? now,
            now, now, new(charge.Provider.Name, attempt.Status, attempt.StatusDetail), attempt.Method, approvedAt, reason);
    }

    private static string? ReviewReason(Charge charge, Guid current, ProviderOrder order, ProviderTransaction credit, bool awaiting)
    {
        if (charge.ChargeId != current)
            return "charge_replaced";
        if (charge.ConfirmedPaymentId is not null)
            return "additional_credit";
        if (charge.Amount != order.TotalAmount || charge.Amount != order.PaidAmount || charge.Amount != credit.Amount ||
            charge.Currency != order.Currency || charge.Currency != credit.Currency)
            return "amount_or_currency_mismatch";
        if (!awaiting)
            return "order_not_awaiting_payment";
        return charge.Status is ChargeStatus.Creating or ChargeStatus.Pending or ChargeStatus.Expired or ChargeStatus.Cancelled
            ? null : "charge_not_payable";
    }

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
            if (stored is not { } charge || charge.Value.Provider.ResourceId is null)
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
                settled.Value.Provider.ResourceId is null || settled.Value.Provider.ResourceId == charge.Value.Provider.ResourceId)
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

    public async Task<Charge?> ConfirmRefundAsync(Guid chargeId, Guid operationId, string providerResourceId,
        string refundId, decimal amount, CancellationToken cancellationToken = default)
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
                return refund.ProviderRefundId == refundId ? charge.Value : null;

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
            if (await CommitAsync([PutCharge(update, charge.Revision), PutPayment(refunded, excess.Revision)], cancellationToken))
                return update;
        }

        throw ConcurrentChange();
    }
}
