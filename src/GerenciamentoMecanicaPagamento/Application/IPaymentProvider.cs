using System.Net;

namespace GerenciamentoMecanicaPagamento.Application;

public interface IPaymentProvider
{
    string? ExternalPosId => null;
    Task<ProviderOrder> CreateAsync(ProviderChargeRequest request, CancellationToken cancellationToken);
    Task<ProviderOrder> GetAsync(string resourceId, CancellationToken cancellationToken);
}

public sealed record ProviderChargeRequest(Guid ChargeId, decimal Amount, string Currency, string? ExternalPosId = null)
{
    public string ExternalReference => ChargeId.ToString("D");
    public string IdempotencyKey => ExternalReference;
}

public sealed record ProviderOrder(string ResourceId, string ExternalReference, string Status,
    decimal TotalAmount, decimal? PaidAmount, string Currency,
    IReadOnlyList<ProviderTransaction> Transactions, string? QrData = null, DateTimeOffset? ExpiresAt = null);

public sealed record ProviderTransaction(string PaymentId, string Status, decimal Amount, string Currency,
    string? StatusDetail = null, string? Method = null, DateTimeOffset? ApprovedAt = null);

public enum PaymentProviderFailureKind { Temporary, Rejected, Uncertain }

public sealed class PaymentProviderException(PaymentProviderFailureKind kind, string message, HttpStatusCode? statusCode = null)
    : HttpRequestException(message, null, statusCode)
{
    public PaymentProviderFailureKind Kind { get; } = kind;
}
