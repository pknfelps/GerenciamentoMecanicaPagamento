using GerenciamentoMecanicaPagamento.Domain;

namespace GerenciamentoMecanicaPagamento.Application;

public sealed record ProviderNotification(string EventKey, string Provider, string? ProviderEventId,
    string ResourceType, string ResourceId, string Action);

public sealed record NotificationLease(string EventKey, Guid ProcessingToken, int AttemptCount = 0);

public interface IIntegrationEventStore
{
    Task<IntegrationEvent> RegisterAsync(ProviderNotification notification, CancellationToken cancellationToken = default);
    Task<IntegrationEvent?> FindAsync(string eventKey, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> FindDueAsync(int limit, CancellationToken cancellationToken = default);
    Task<bool> TryResumeAsync(string eventKey, CancellationToken cancellationToken = default);
    Task<IntegrationEvent?> TryAcquireAsync(string eventKey, TimeSpan leaseDuration, bool resumeFailed = false,
        CancellationToken cancellationToken = default);
    Task<bool> TryCompleteAsync(NotificationLease lease, Guid? chargeId = null, CancellationToken cancellationToken = default);
    Task<bool> TryFailAsync(NotificationLease lease, string errorCode, bool retryable, Guid? chargeId = null,
        CancellationToken cancellationToken = default, DateTimeOffset? retryAt = null);
}
