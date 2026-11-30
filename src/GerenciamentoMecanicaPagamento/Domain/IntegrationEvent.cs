namespace GerenciamentoMecanicaPagamento.Domain;

public enum IntegrationEventStatus { Pending, Processing, Processed, Failed }

public sealed record IntegrationEvent(string EventKey, string Provider, string? ProviderEventId,
    string ResourceType, string ResourceId, string Action, DateTimeOffset ReceivedAt, IntegrationEventStatus Status,
    int AttemptCount = 0, DateTimeOffset? LastAttemptAt = null, Guid? ChargeId = null, DateTimeOffset? ProcessedAt = null,
    Guid? ProcessingToken = null, DateTimeOffset? LeaseExpiresAt = null, string? LastErrorCode = null,
    int CycleAttemptCount = 0)
{
    public const int MaxAttempts = 5;
}
