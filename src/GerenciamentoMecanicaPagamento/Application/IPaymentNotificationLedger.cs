using GerenciamentoMecanicaPagamento.Domain;

namespace GerenciamentoMecanicaPagamento.Application;

public sealed record ObservedPaymentAttempt(ProviderTransaction Transaction, PaymentStatus Status);

public sealed record ChargeNotificationOutcome(Guid ChargeId, string ProviderResourceId,
    ChargeProviderOutcome? ChargeOutcome = null, ObservedPaymentAttempt? PaymentAttempt = null);

public interface IPaymentNotificationLedger
{
    Task<bool> ApplyOutcomeAsync(NotificationLease lease, ChargeNotificationOutcome outcome,
        CancellationToken cancellationToken = default);
    Task<Payment?> RecordCreditAsync(NotificationLease lease, Guid chargeId, ProviderOrder order, string providerPaymentId,
        bool orderAwaitingPayment, CancellationToken cancellationToken = default);
    Task<bool> RecordCreditsForReviewAsync(NotificationLease lease, Guid chargeId, ProviderOrder order,
        CancellationToken cancellationToken = default);
    Task<Charge?> ConfirmRefundAsync(NotificationLease lease, Guid chargeId, Guid operationId, string providerResourceId,
        string refundId, decimal amount, CancellationToken cancellationToken = default);
}
