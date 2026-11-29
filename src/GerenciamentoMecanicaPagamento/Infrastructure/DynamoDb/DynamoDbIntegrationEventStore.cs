using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using static GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb.DynamoDbAttributes;

namespace GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

internal sealed class DynamoDbIntegrationEventStore(IAmazonDynamoDB client, string table, TimeProvider clock) : IIntegrationEventStore
{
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

    public async Task<IntegrationEvent?> TryAcquireAsync(string eventKey, TimeSpan leaseDuration, bool resumeFailed = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventKey);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        var now = clock.GetUtcNow();
        var eligible = "#status = :pending OR (#status = :processing AND lease_expires_at <= :now)";
        var values = new Dictionary<string, AttributeValue>
        {
            [":notification"] = Text(IntegrationEventDocument.RecordType),
            [":pending"] = Text("PENDING"),
            [":processing"] = Text("PROCESSING"),
            [":now"] = Timestamp(now),
            [":lease"] = Timestamp(now + leaseDuration),
            [":token"] = Id(Guid.NewGuid()),
            [":one"] = Number(1)
        };
        if (resumeFailed)
        {
            eligible += " OR #status = :failed";
            values[":failed"] = Text("FAILED");
        }

        var update = new Update
        {
            TableName = table,
            Key = IntegrationEventDocument.Key(eventKey),
            ConditionExpression = $"record_type = :notification AND ({eligible})",
            UpdateExpression = "SET #status = :processing, processing_token = :token, lease_expires_at = :lease, last_attempt_at = :now ADD attempt_count :one",
            ExpressionAttributeNames = new() { ["#status"] = "status" },
            ExpressionAttributeValues = values
        };
        return await UpdateAsync(update, cancellationToken);
    }

    public async Task<bool> TryCompleteAsync(NotificationLease lease, Guid? chargeId = null, CancellationToken cancellationToken = default) =>
        await UpdateAsync(IntegrationEventDocument.Finish(table, lease, clock.GetUtcNow(), chargeId), cancellationToken) is not null;

    public async Task<bool> TryFailAsync(NotificationLease lease, string errorCode, bool retryable, Guid? chargeId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        return await UpdateAsync(IntegrationEventDocument.Finish(table, lease, clock.GetUtcNow(), chargeId, errorCode, retryable),
            cancellationToken) is not null;
    }

    private async Task<IntegrationEvent?> UpdateAsync(Update update, CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.UpdateItemAsync(new UpdateItemRequest
            {
                TableName = update.TableName,
                Key = update.Key,
                ConditionExpression = update.ConditionExpression,
                UpdateExpression = update.UpdateExpression,
                ExpressionAttributeNames = update.ExpressionAttributeNames,
                ExpressionAttributeValues = update.ExpressionAttributeValues,
                ReturnValues = ReturnValue.ALL_NEW
            }, cancellationToken);
            return IntegrationEventDocument.Read(response.Attributes);
        }
        catch (ConditionalCheckFailedException)
        {
            return null;
        }
    }
}
