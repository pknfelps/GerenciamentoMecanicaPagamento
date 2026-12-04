using GerenciamentoMecanicaPagamento.Domain;

namespace GerenciamentoMecanicaPagamento.Application;

internal static class RefundVerification
{
    internal static bool IsFullUnrefundedCredit(Charge charge, ProviderOrder order, string paymentId) =>
        MatchesCharge(charge, order) && order.Status == "processed" && order.StatusDetail != "partially_refunded" &&
        order.Refunds is not { Count: > 0 } &&
        order.Transactions is [{ Status: "processed", StatusDetail: "accredited" } payment] &&
        payment.PaymentId == paymentId && order.MatchesAccreditedPayment(payment, charge.Amount, charge.Currency);

    internal static ProviderRefund? ReadConfirmed(Charge charge, ChargeRefund request, ProviderOrder order) =>
        MatchesCharge(charge, order) && order.Status == "refunded" &&
        order.Refunds is [{ Status: "processed" } refund] && !string.IsNullOrWhiteSpace(refund.RefundId) &&
        refund.PaymentId == request.ProviderPaymentId && refund.Amount == request.Amount && refund.Amount == charge.Amount
            ? refund : null;

    private static bool MatchesCharge(Charge charge, ProviderOrder order) =>
        order.ResourceId == charge.Provider.ResourceId && order.Currency == "BRL" &&
        order.Currency == charge.Currency && order.TotalAmount == charge.Amount &&
        Guid.TryParseExact(order.ExternalReference, "D", out var reference) && reference == charge.ChargeId;
}
