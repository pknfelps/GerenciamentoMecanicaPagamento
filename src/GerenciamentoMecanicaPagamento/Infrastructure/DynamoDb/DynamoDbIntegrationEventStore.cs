using Amazon.DynamoDBv2;
using GerenciamentoMecanica.Observability;
using Amazon.DynamoDBv2.Model;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using static GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb.DynamoDbAttributes;

namespace GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

internal sealed class DynamoDbIntegrationEventStore(IAmazonDynamoDB client, string table, TimeProvider clock, ILogger<DynamoDbIntegrationEventStore>? logger = null) : IIntegrationEventStore
{
    internal const string WorkIndex = "NotificationWork";

    public async Task<IntegrationEvent> RegisterAsync(ProviderNotification notification, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(notification.EventKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(notification.Provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(notification.ResourceType);
        ArgumentException.ThrowIfNullOrWhiteSpace(notification.ResourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(notification.Action);
        if (notification.EventKey.StartsWith("outbox#", StringComparison.Ordinal) ||
            notification.EventKey.StartsWith("inbox#", StringComparison.Ordinal))
            throw new ArgumentException("A chave pertence à mensageria de Pagamento.", nameof(notification));

        var item = IntegrationEventDocument.Pending(notification, clock.GetUtcNow());
        try
        {
            await client.PutItemAsync(new PutItemRequest
            {
                TableName = table,
                Item = item,
                ConditionExpression = "attribute_not_exists(event_key)"
            }, cancellationToken);
            return IntegrationEventDocument.Read(item)!;
        }
        catch (ConditionalCheckFailedException)
        {
            return await FindAsync(notification.EventKey, cancellationToken) ??
                throw new InvalidOperationException("A chave já está em uso por outro tipo de registro.");
        }
    }

    public async Task<IntegrationEvent?> FindAsync(string eventKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventKey);
        var response = await client.GetItemAsync(new GetItemRequest
        {
            TableName = table,
            Key = IntegrationEventDocument.Key(eventKey),
            ConsistentRead = true
        }, cancellationToken);
        return IntegrationEventDocument.Read(response.Item);
    }

    public async Task<IReadOnlyList<string>> FindDueAsync(int limit, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var response = await client.QueryAsync(new QueryRequest
        {
            TableName = table,
            IndexName = WorkIndex,
            KeyConditionExpression = "notification_partition = :partition AND notification_due_at <= :now",
            ExpressionAttributeValues = new()
            {
                [":partition"] = Text(IntegrationEventDocument.RecordType),
                [":now"] = Timestamp(clock.GetUtcNow())
            },
            ProjectionExpression = "event_key",
            Limit = limit
        }, cancellationToken);
        return response.Items?.Select(item => item["event_key"].S).ToArray() ?? [];
    }

    public async Task<IntegrationEvent?> TryAcquireAsync(string eventKey, TimeSpan leaseDuration, bool resumeFailed = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventKey);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);

        if (resumeFailed)
            await TryResumeAsync(eventKey, cancellationToken);

        var now = clock.GetUtcNow();
        var due = """
            ((#status = :pending AND (attribute_not_exists(notification_due_at) OR notification_due_at <= :now))
                OR (#status = :processing AND lease_expires_at <= :now))
            """;
        var claimed = await UpdateAsync(new()
        {
            TableName = table,
            Key = IntegrationEventDocument.Key(eventKey),
            ConditionExpression = $"record_type = :record AND {due} AND (attribute_not_exists(cycle_attempt_count) OR cycle_attempt_count < :max)",
            UpdateExpression = """
                SET #status = :processing, processing_token = :token, lease_expires_at = :lease, last_attempt_at = :now,
                    notification_partition = :record, notification_due_at = :lease
                ADD attempt_count :one, cycle_attempt_count :one
                """,
            ExpressionAttributeNames = new() { ["#status"] = "status" },
            ExpressionAttributeValues = new()
            {
                [":record"] = Text(IntegrationEventDocument.RecordType),
                [":pending"] = Text("PENDING"), [":processing"] = Text("PROCESSING"),
                [":now"] = Timestamp(now), [":lease"] = Timestamp(now + leaseDuration), [":token"] = Id(Guid.NewGuid()),
                [":one"] = Number(1), [":max"] = Number(IntegrationEvent.MaxAttempts)
            }
        }, cancellationToken);
        if (claimed is not null)
            return claimed;

        // An abandoned fifth attempt must leave the work queue without issuing a sixth attempt.
        await UpdateAsync(new()
        {
            TableName = table,
            Key = IntegrationEventDocument.Key(eventKey),
            ConditionExpression = $"record_type = :record AND {due} AND cycle_attempt_count >= :max",
            UpdateExpression = """
                SET #status = :failed, last_error_code = :error
                REMOVE processing_token, lease_expires_at, notification_partition, notification_due_at
                """,
            ExpressionAttributeNames = new() { ["#status"] = "status" },
            ExpressionAttributeValues = new()
            {
                [":record"] = Text(IntegrationEventDocument.RecordType),
                [":pending"] = Text("PENDING"), [":processing"] = Text("PROCESSING"), [":failed"] = Text("FAILED"),
                [":now"] = Timestamp(now), [":max"] = Number(IntegrationEvent.MaxAttempts),
                [":error"] = Text("attempt_budget_exhausted")
            }
        }, cancellationToken);
        return null;
    }

    public async Task<bool> TryResumeAsync(string eventKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventKey);
        return await UpdateAsync(new()
        {
            TableName = table,
            Key = IntegrationEventDocument.Key(eventKey),
            ConditionExpression = "record_type = :record AND #status = :failed",
            UpdateExpression = """
                SET #status = :pending, cycle_attempt_count = :zero, notification_partition = :record, notification_due_at = :now
                """,
            ExpressionAttributeNames = new() { ["#status"] = "status" },
            ExpressionAttributeValues = new()
            {
                [":record"] = Text(IntegrationEventDocument.RecordType),
                [":failed"] = Text("FAILED"), [":pending"] = Text("PENDING"), [":zero"] = Number(0),
                [":now"] = Timestamp(clock.GetUtcNow())
            }
        }, cancellationToken) is not null;
    }

    public async Task<bool> TryCompleteAsync(NotificationLease lease, Guid? chargeId = null, CancellationToken cancellationToken = default) =>
        await UpdateAsync(IntegrationEventDocument.Finish(table, lease, clock.GetUtcNow(), chargeId), cancellationToken) is not null;

    public async Task<bool> TryFailAsync(NotificationLease lease, string errorCode, bool retryable, Guid? chargeId = null,
        CancellationToken cancellationToken = default, DateTimeOffset? retryAt = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        return await UpdateAsync(IntegrationEventDocument.Finish(table, lease, clock.GetUtcNow(), chargeId, errorCode, retryable,
            retryAt: retryAt), cancellationToken) is not null;
    }

    private async Task<IntegrationEvent?> UpdateAsync(Update update, CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.UpdateItemAsync(new UpdateItemRequest
            {
                TableName = table,
                Key = update.Key,
                ConditionExpression = update.ConditionExpression,
                UpdateExpression = update.UpdateExpression,
                ExpressionAttributeNames = update.ExpressionAttributeNames,
                ExpressionAttributeValues = update.ExpressionAttributeValues,
                ReturnValues = ReturnValue.ALL_NEW
            }, cancellationToken);
            var item = IntegrationEventDocument.Read(response.Attributes);
            if (item is not null)
            {
                var state = item.Status switch
                {
                    IntegrationEventStatus.Failed => "FAILED", IntegrationEventStatus.Pending => "PENDING",
                    IntegrationEventStatus.Processed => "PROCESSED", _ => null
                };
                if (state is not null)
                    OperationSignals.Record("webhook.process", state switch
                    {
                        "FAILED" => "failed", "PENDING" when item.CycleAttemptCount == 0 => "resumed",
                        "PENDING" => "retry_scheduled", _ when item.AttemptCount > 1 => "recovered", _ => "succeeded"
                    }, state, item.AttemptCount, new(ChargeId: item.ChargeId, ProviderNotificationKey: item.EventKey), logger);
            }
            return item;
        }
        catch (ConditionalCheckFailedException)
        {
            return null;
        }
    }
}
