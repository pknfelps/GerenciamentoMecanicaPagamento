using GerenciamentoMecanicaPagamento.Domain;

namespace GerenciamentoMecanicaPagamento.Application;

internal static class ChargeCreation
{
    private static readonly TimeSpan CreateRetryWindow = TimeSpan.FromHours(24);

    internal static async Task<bool> TryCompleteAsync(Charge charge, IPaymentProvider provider, IPaymentLedger ledger,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        if (charge.Status != ChargeStatus.Creating)
            return true;

        var prepared = await ledger.PrepareChargeCreationAsync(charge.ChargeId, provider.ExternalPosId, cancellationToken);
        if (prepared is null)
            return false;

        charge = prepared.Charge;
        if (charge.Status != ChargeStatus.Creating)
            return true;

        // The Orders API documents key conflicts within 24 hours. Older requests require reconciliation.
        if (charge.Provider.ResourceId is null && charge.Provider.CreationRequestedAt is DateTimeOffset requestedAt &&
            clock.GetUtcNow() - requestedAt >= CreateRetryWindow)
            return false;

        ProviderOrder order;
        try
        {
            order = charge.Provider.ResourceId is { } resource
                ? await provider.GetAsync(resource, cancellationToken)
                : await provider.CreateAsync(new(charge.ChargeId, charge.Amount, charge.Currency, charge.Provider.ExternalPosId),
                    cancellationToken);
        }
        catch (PaymentProviderException error) when (error.Kind == PaymentProviderFailureKind.Rejected && prepared.IsFirstRequest)
        {
            var reason = error.StatusCode is { } status ? $"provider_http_{(int)status}" : "provider_rejected";
            return await ledger.RecordChargeOutcomeAsync(charge.ChargeId,
                new(ChargeStatus.CreationFailed, FailureCode: reason), cancellationToken) is not null;
        }
        catch (PaymentProviderException)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(order.ResourceId) ||
            charge.Provider.ResourceId is { } linkedResource && order.ResourceId != linkedResource ||
            !Guid.TryParse(order.ExternalReference, out var reference) || reference != charge.ChargeId ||
            order.TotalAmount != charge.Amount || order.Currency != charge.Currency)
            return false;

        var outcome = order.Status switch
        {
            "created" when !string.IsNullOrWhiteSpace(order.QrData) => ChargeStatus.Pending,
            "expired" => ChargeStatus.Expired,
            "canceled" => ChargeStatus.Cancelled,
            _ => ChargeStatus.Creating
        };
        var attempt = ReadAttempt(order, charge, outcome);
        if (outcome == ChargeStatus.Pending && order.Transactions.Count != 0 && attempt is null)
            outcome = ChargeStatus.Creating;

        var recorded = await ledger.RecordChargeOutcomeAsync(charge.ChargeId, new(outcome, order.ResourceId,
            QrData: outcome == ChargeStatus.Pending ? order.QrData : null, ExpiresAt: order.ExpiresAt, PaymentAttempt: attempt),
            cancellationToken);
        return recorded is not null && recorded.Status != ChargeStatus.Creating;
    }

    private static ObservedPaymentAttempt? ReadAttempt(ProviderOrder order, Charge charge, ChargeStatus status)
    {
        if (order.Transactions is not [var payment] || string.IsNullOrWhiteSpace(payment.PaymentId) ||
            payment.Amount != charge.Amount || payment.Currency != charge.Currency)
            return null;

        PaymentStatus? state = (status, payment.Status) switch
        {
            (ChargeStatus.Pending, "created") => PaymentStatus.Pending,
            (ChargeStatus.Expired, "expired") => PaymentStatus.Expired,
            (ChargeStatus.Cancelled, "canceled") => PaymentStatus.Cancelled,
            _ => null
        };
        return state is { } known ? new(payment, known) : null;
    }
}
