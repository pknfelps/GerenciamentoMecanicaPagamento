namespace GerenciamentoMecanicaPagamento.Domain;

public enum ChargeStatus { Creating, CreationFailed, Pending, Paid, Expired, Cancelled, Refunded }

public sealed record ChargeProvider(string Name, string? ResourceId = null, string? ExternalPosId = null,
    DateTimeOffset? CreationRequestedAt = null);

public sealed record ChargeRefund(Guid OperationId, string ProviderPaymentId, decimal Amount, DateTimeOffset RequestedAt,
    string? ProviderRefundId = null, DateTimeOffset? ConfirmedAt = null);

public sealed record Charge(Guid ChargeId, Guid OrderId, int QuoteVersion, decimal Amount, string Currency,
    ChargeStatus Status, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, ChargeProvider Provider,
    DateTimeOffset? ExpiresAt = null, DateTimeOffset? PaidAt = null, string? ConfirmedPaymentId = null,
    Guid? ReplacesChargeId = null, string? QrData = null, string? CreationFailureCode = null, ChargeRefund? Refund = null);
