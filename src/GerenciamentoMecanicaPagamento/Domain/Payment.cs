namespace GerenciamentoMecanicaPagamento.Domain;

public enum PaymentStatus { Pending, Approved, Rejected, Expired, Cancelled, ReviewRequired, Refunded }

public sealed record PaymentProvider(string Name, string Status, string? StatusDetail = null);

public sealed record Payment(Guid ChargeId, string ProviderPaymentId, decimal Amount, string Currency,
    PaymentStatus Status, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset VerifiedAt,
    PaymentProvider Provider, string? Method = null, DateTimeOffset? ApprovedAt = null, string? ReviewReason = null)
{
    internal bool HasRecordedCredit => Status is PaymentStatus.Approved or PaymentStatus.ReviewRequired or PaymentStatus.Refunded;
}
