using System.Net;

namespace GerenciamentoMecanicaPagamento.Application;

public interface IPaymentProvider
{
    string? ExternalPosId => null;
    Task<ProviderOrder> CreateAsync(ProviderChargeRequest request, CancellationToken cancellationToken);
    Task<ProviderOrder> GetAsync(string resourceId, CancellationToken cancellationToken);
    Task<ProviderOrder> CancelAsync(string resourceId, string idempotencyKey, CancellationToken cancellationToken);
    Task RefundAsync(string resourceId, string idempotencyKey, CancellationToken cancellationToken);
}

public sealed record ProviderChargeRequest(Guid ChargeId, decimal Amount, string Currency, string? ExternalPosId = null)
{
    public string ExternalReference => ChargeId.ToString("D");
    public string IdempotencyKey => ExternalReference;
}

public sealed record ProviderOrder(string ResourceId, string ExternalReference, string Status,
    decimal TotalAmount, decimal? PaidAmount, string Currency,
    IReadOnlyList<ProviderTransaction> Transactions, string? QrData = null, DateTimeOffset? ExpiresAt = null,
    IReadOnlyList<ProviderRefund>? Refunds = null, string? StatusDetail = null)
{
    // The transaction also checks the current pointer and charge and closes the notification.
    internal const int MaxReviewCredits = 97;

    internal ProviderTransaction[]? ReadAccreditedCredits()
    {
        var credits = Transactions.Where(payment => payment is { Status: "processed", StatusDetail: "accredited" }).ToArray();
        if (credits.Length == 0)
            return credits;

        var counts = Transactions.ToLookup(payment => payment.PaymentId, StringComparer.Ordinal);
        return credits.All(payment => !string.IsNullOrWhiteSpace(payment.PaymentId) && counts[payment.PaymentId].Count() == 1)
            ? credits : null;
    }

    internal bool MatchesAccreditedPayment(ProviderTransaction payment, decimal amount, string currency) =>
        PaidAmount == amount && MatchesIndividualCredit(payment, amount, currency);

    internal bool MatchesIndividualCredit(ProviderTransaction payment, decimal amount, string currency) =>
        currency == "BRL" && Currency == currency && payment.Currency == currency &&
        TotalAmount == amount && payment.Amount == amount && (payment.PaidAmount is null || payment.PaidAmount == amount);
}

public sealed record ProviderTransaction(string PaymentId, string Status, decimal Amount, string Currency,
    string? StatusDetail = null, string? Method = null, DateTimeOffset? ApprovedAt = null, decimal? PaidAmount = null);

public sealed record ProviderRefund(string RefundId, string PaymentId, decimal Amount, string Status);

public enum PaymentProviderFailureKind { Temporary, Rejected, Uncertain, ResourceMismatch }

public sealed class PaymentProviderException(PaymentProviderFailureKind kind, string message, HttpStatusCode? statusCode = null)
    : HttpRequestException(message, null, statusCode)
{
    public PaymentProviderFailureKind Kind { get; } = kind;
}
