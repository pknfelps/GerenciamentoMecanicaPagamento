using GerenciamentoMecanicaPagamento.Domain;
using System.Net;

namespace GerenciamentoMecanicaPagamento.Application;

internal sealed class NotificationProcessor(IIntegrationEventStore events, IPaymentProvider provider, IPaymentLedger ledger,
    IPaymentNotificationLedger notifications, IOrderPaymentState orders, TimeProvider clock, ILogger<NotificationProcessor>? logger = null)
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(45);

    internal async Task ProcessAsync(string eventKey, CancellationToken cancellationToken)
    {
        var item = await events.TryAcquireAsync(eventKey, LeaseDuration, cancellationToken: cancellationToken);
        if (item?.ProcessingToken is not Guid token)
            return;

        var lease = new NotificationLease(item.EventKey, token, item.AttemptCount);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await VerifyAsync(item, lease, budget.Token);
        }
        catch (PaymentProviderException error) when (error.Kind == PaymentProviderFailureKind.ResourceMismatch)
        {
            await FailAsync(item, lease, "provider_order_mismatch", false, item.ChargeId, cancellationToken);
        }
        catch (HttpRequestException error)
        {
            var retryable = error is PaymentProviderException failure
                ? failure.Kind != PaymentProviderFailureKind.Rejected
                : error.StatusCode is null or HttpStatusCode.NotFound or HttpStatusCode.RequestTimeout
                or HttpStatusCode.TooManyRequests || (int)error.StatusCode.Value >= 500;
            await FailAsync(item, lease, retryable ? "verification_unavailable" : "verification_rejected", retryable,
                item.ChargeId, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await FailAsync(item, lease, "verification_timeout", true, item.ChargeId, cancellationToken);
        }
    }

    private async Task VerifyAsync(IntegrationEvent item, NotificationLease lease, CancellationToken cancellationToken)
    {
        if (item.Provider != "mercado-pago" || item.ResourceType != "order")
        {
            await events.TryCompleteAsync(lease, cancellationToken: cancellationToken);
            return;
        }

        var verified = await provider.GetAsync(item.ResourceId, cancellationToken);
        if (verified.ResourceId != item.ResourceId || !Guid.TryParse(verified.ExternalReference, out var chargeId) ||
            chargeId == Guid.Empty || (item.ChargeId is Guid knownCharge && knownCharge != chargeId))
        {
            await FailAsync(item, lease, "provider_order_mismatch", false, item.ChargeId, cancellationToken);
            return;
        }

        var charge = await ledger.FindChargeAsync(chargeId, cancellationToken);
        if (charge?.Provider.Name != item.Provider)
        {
            await FailAsync(item, lease, "charge_not_found", false, null, cancellationToken);
            return;
        }
        if (charge.Provider.ResourceId is null && charge.Status == ChargeStatus.Creating)
        {
            await FailAsync(item, lease, "charge_not_linked", true, chargeId, cancellationToken);
            return;
        }
        if (charge.Provider.ResourceId != verified.ResourceId)
        {
            await FailAsync(item, lease, "provider_order_mismatch", false, item.ChargeId, cancellationToken);
            return;
        }

        if (verified.Status == "refunded")
        {
            if (charge.Refund is not { } request || RefundVerification.ReadConfirmed(charge, request, verified) is not { } refund)
                await FailAsync(item, lease, "refund_verification_required", charge.Refund is not null, chargeId, cancellationToken);
            else if (await notifications.ConfirmRefundAsync(lease, chargeId, request.OperationId, verified.ResourceId,
                refund.RefundId, refund.Amount, cancellationToken) is null)
                await FailAsync(item, lease, "refund_not_applied", true, chargeId, cancellationToken);
            return;
        }

        if (verified.Status == "processed")
        {
            var credits = verified.ReadAccreditedCredits();
            if (credits is null || credits.Length > ProviderOrder.MaxReviewCredits)
            {
                await FailAsync(item, lease, credits is null ? "ambiguous_provider_credit" : "credit_batch_too_large",
                    false, chargeId, cancellationToken);
                return;
            }
            if (credits.Length > 1)
            {
                if (!await notifications.RecordCreditsForReviewAsync(lease, chargeId, verified, cancellationToken))
                    await FailAsync(item, lease, "credit_not_applied", true, chargeId, cancellationToken);
                return;
            }
            if (credits is [var credit])
            {
                await ConfirmCreditAsync(item, lease, charge, verified, credit, cancellationToken);
                return;
            }
        }

        if (charge.Currency != "BRL" || verified.TotalAmount != charge.Amount || verified.Currency != charge.Currency ||
            verified.Transactions.Any(transaction => transaction.Amount != charge.Amount || transaction.Currency != charge.Currency))
        {
            await FailAsync(item, lease, "amount_or_currency_mismatch", false, chargeId, cancellationToken);
            return;
        }

        if (verified.Status == "processed")
        {
            await FailAsync(item, lease, "credit_not_confirmed", true, chargeId, cancellationToken);
            return;
        }

        var outcome = verified.Status switch
        {
            "created" when !string.IsNullOrWhiteSpace(verified.QrData) =>
                new ChargeProviderOutcome(ChargeStatus.Pending, verified.ResourceId, verified.QrData, verified.ExpiresAt),
            "expired" => new ChargeProviderOutcome(ChargeStatus.Expired, verified.ResourceId),
            "canceled" => new ChargeProviderOutcome(ChargeStatus.Cancelled, verified.ResourceId),
            _ => null
        };
        var attempt = verified.Transactions is [var identified] && !string.IsNullOrWhiteSpace(identified.PaymentId)
            ? identified : null;
        var attemptStatus = attempt?.Status switch
        {
            "created" => PaymentStatus.Pending,
            "expired" => PaymentStatus.Expired,
            "canceled" => PaymentStatus.Cancelled,
            "failed" or "rejected" => PaymentStatus.Rejected,
            _ => (PaymentStatus?)null
        };
        var observation = attempt is not null && attemptStatus is PaymentStatus status ? new ObservedPaymentAttempt(attempt, status) : null;
        if (!await notifications.ApplyOutcomeAsync(lease, new(chargeId, verified.ResourceId, outcome, observation), cancellationToken))
            await FailAsync(item, lease, "observation_not_applied", true, chargeId, cancellationToken);
        else
            LogObservation(charge, outcome?.Status.ToString() ?? "observed");
    }

    private async Task ConfirmCreditAsync(IntegrationEvent item, NotificationLease lease, Charge charge, ProviderOrder verified,
        ProviderTransaction credit, CancellationToken cancellationToken)
    {
        var matches = verified.MatchesAccreditedPayment(credit, charge.Amount, charge.Currency);
        var awaiting = false;
        if (matches && charge.ConfirmedPaymentId is null &&
            (await ledger.FindCurrentChargeAsync(charge.OrderId, cancellationToken)) is { ConfirmedPaymentId: null } current &&
            current.ChargeId == charge.ChargeId &&
            (await ledger.FindPaymentAsync(charge.ChargeId, credit.PaymentId, cancellationToken))?.HasRecordedCredit != true)
        {
            var state = await orders.ReadPaymentStateAsync(charge.OrderId, cancellationToken);
            awaiting = state is { Status: "WaitingForPayment" } && state.ApprovedQuoteVersion == charge.QuoteVersion;
        }

        var payment = await notifications.RecordCreditAsync(lease, charge.ChargeId, verified, credit.PaymentId, awaiting, cancellationToken);
        if (payment is null)
            await FailAsync(item, lease, "credit_not_applied", true, charge.ChargeId, cancellationToken);
        else
            LogObservation(charge, payment.Status.ToString());
    }

    private void LogObservation(Charge charge, string outcome) =>
        logger?.LogInformation(
            "Resultado financeiro {outcome}. OS {order_id}, versão {quote_version}, cobrança {charge_id}.",
            outcome, charge.OrderId, charge.QuoteVersion, charge.ChargeId);

    private Task<bool> FailAsync(IntegrationEvent item, NotificationLease lease, string reason, bool recoverable, Guid? chargeId,
        CancellationToken cancellationToken)
    {
        var retry = recoverable && item.CycleAttemptCount < IntegrationEvent.MaxAttempts;
        return events.TryFailAsync(lease, reason, retry, chargeId, cancellationToken,
            retry ? clock.GetUtcNow().AddSeconds(1 << (item.CycleAttemptCount - 1)) : null);
    }
}
