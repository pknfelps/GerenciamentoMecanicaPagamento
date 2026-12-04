using GerenciamentoMecanicaPagamento.Domain;

namespace GerenciamentoMecanicaPagamento.Application;

public sealed record StartChargeRequest(Guid OrderId, int QuoteVersion, Guid LockOperationId);
public sealed record ReplaceChargeRequest(Guid OrderId, Guid PreviousChargeId, Guid NewChargeId, bool OrderAwaitingPayment);
public sealed record PreparedChargeCreation(Charge Charge, bool IsFirstRequest);
public sealed record ChargeProviderOutcome(ChargeStatus Status, string? ResourceId = null, string? QrData = null,
    DateTimeOffset? ExpiresAt = null, string? FailureCode = null, ObservedPaymentAttempt? PaymentAttempt = null,
    bool RequireCurrentCharge = false);

public interface IPaymentLedger
{
    Task<Charge?> FindChargeAsync(Guid chargeId, CancellationToken cancellationToken = default);
    Task<Charge?> FindCurrentChargeAsync(Guid orderId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Charge>> ListChargesAsync(Guid orderId, CancellationToken cancellationToken = default);
    Task<Payment?> FindPaymentAsync(Guid chargeId, string providerPaymentId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Payment>> ListPaymentsAsync(Guid chargeId, CancellationToken cancellationToken = default);

    // Start is for ReservationCompleted. A repeat always returns the original charge, even after substitution.
    Task<Charge?> StartChargeAsync(StartChargeRequest request, CancellationToken cancellationToken = default);
    Task<PreparedChargeCreation?> PrepareChargeCreationAsync(Guid chargeId, string? externalPosId,
        CancellationToken cancellationToken = default);
    Task<Charge?> ReplaceChargeAsync(ReplaceChargeRequest request, CancellationToken cancellationToken = default);
    Task<Charge?> RecordChargeOutcomeAsync(Guid chargeId, ChargeProviderOutcome outcome, CancellationToken cancellationToken = default);

    Task<Payment?> RecordAttemptAsync(Guid chargeId, string providerResourceId, ProviderTransaction attempt,
        PaymentStatus status, CancellationToken cancellationToken = default);
    Task<Payment?> RecordCreditAsync(Guid chargeId, ProviderOrder order, string providerPaymentId,
        bool orderAwaitingPayment, CancellationToken cancellationToken = default);

    // The caller verifies the duplicate credit and the provider's order before asking to reserve a refund.
    Task<Charge?> PrepareVerifiedRefundAsync(Guid chargeId, string providerPaymentId, CancellationToken cancellationToken = default);
    Task<Charge?> ConfirmRefundAsync(Guid chargeId, Guid operationId, string providerResourceId, string refundId,
        decimal amount, CancellationToken cancellationToken = default);
}
