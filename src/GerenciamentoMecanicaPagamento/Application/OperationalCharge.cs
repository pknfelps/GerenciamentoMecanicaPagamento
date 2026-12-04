using GerenciamentoMecanicaPagamento.Domain;

namespace GerenciamentoMecanicaPagamento.Application;

internal static class OperationalCharge
{
    internal static bool CanCheckUnavailable(Charge charge) =>
        charge is { Provider: { Name: "mercado-pago", ResourceId.Length: > 0 }, ConfirmedPaymentId: null,
            Status: ChargeStatus.Pending or ChargeStatus.Expired or ChargeStatus.Cancelled };

    internal static async Task<bool> AwaitsPaymentAsync(Charge charge, IOrderPaymentState orders, CancellationToken cancellationToken)
    {
        var state = await orders.ReadPaymentStateAsync(charge.OrderId, cancellationToken);
        return state is { Status: "WaitingForPayment" } && state.ApprovedQuoteVersion == charge.QuoteVersion;
    }

    internal static bool IsLinkedAndUnpaid(Charge charge, ProviderOrder order) =>
        order.ResourceId == charge.Provider.ResourceId &&
        Guid.TryParseExact(order.ExternalReference, "D", out var reference) && reference == charge.ChargeId &&
        charge.Currency == "BRL" && order.Currency == charge.Currency && order.TotalAmount == charge.Amount &&
        order.PaidAmount is (null or 0m) && !order.Transactions.Any(payment =>
            payment.Currency != charge.Currency || payment.Amount != charge.Amount ||
            payment.PaidAmount is not (null or 0m) || payment.Status == "processed" || payment.StatusDetail == "accredited");

    internal static ChargeProviderOutcome? ReadUnavailable(Charge charge, ProviderOrder order)
    {
        ChargeStatus? status = order.Status switch
        {
            "canceled" => ChargeStatus.Cancelled,
            "expired" => ChargeStatus.Expired,
            _ => null
        };
        return status is { } terminal && IsLinkedAndUnpaid(charge, order)
            ? new(terminal, order.ResourceId, PaymentAttempt: ReadAttempt(order, charge, terminal), RequireCurrentCharge: true)
            : null;
    }

    internal static ObservedPaymentAttempt? ReadAttempt(ProviderOrder order, Charge charge, ChargeStatus status)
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
