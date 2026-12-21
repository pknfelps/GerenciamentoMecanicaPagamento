using Amazon.DynamoDBv2;
using GerenciamentoMecanica.Observability;
using Amazon.DynamoDBv2.DocumentModel;
using Amazon.DynamoDBv2.Model;
using static GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb.DynamoDbAttributes;
using Item = System.Collections.Generic.Dictionary<string, Amazon.DynamoDBv2.Model.AttributeValue>;

namespace GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

internal sealed record OutboxLease(string EventKey, Guid MessageId, Guid Token, string Destination, string Body, int Attempt,
    Guid? OrderId, string? MessageType, string TraceParent);

internal sealed class DynamoDbOutboxStore(IAmazonDynamoDB client, string table, TimeProvider clock, ILogger<DynamoDbOutboxStore>? logger = null)
{
    internal const int MaxAttempts = 5;
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);

    public async Task<OutboxLease?> TryAcquireNextAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var due = Timestamp(now);
        var query = FindWork(DynamoDbOutbox.Due, "<=", due);
        do
        {
            var page = await client.QueryAsync(query, cancellationToken);
            foreach (var item in page.Items ?? [])
            {
                var eventKey = item["event_key"].S;
                var token = Guid.NewGuid();
                var claimed = await TryUpdateAsync("record_type = :outbox AND outbox_partition = :due " +
                    "AND outbox_position <= :now AND attempt_count < :limit " +
                    "AND (#status = :pending OR (#status = :processing AND lease_expires_at <= :now))",
                    "SET #status = :processing, processing_token = :token, lease_expires_at = :until, " +
                    "outbox_position = :until, last_attempt_at = :now ADD attempt_count :one",
                    eventKey, new()
                    {
                        [":outbox"] = Text(DynamoDbOutbox.RecordType), [":due"] = Text(DynamoDbOutbox.Due),
                        [":now"] = due, [":limit"] = Number(MaxAttempts), [":pending"] = Text("PENDING"),
                        [":processing"] = Text("PROCESSING"), [":token"] = Id(token),
                        [":until"] = Timestamp(now + LeaseDuration), [":one"] = Number(1)
                    }, cancellationToken);
                if (claimed is not null)
                {
                    var message = claimed["message"].M;
                    return new(eventKey, ReadId(claimed["message_id"]), token, claimed["destination"].S,
                        Document.FromAttributeMap(message).ToJson(), ReadInteger(claimed["attempt_count"]),
                        Guid.TryParse(message.GetValueOrDefault("order_id")?.S, out var orderId) ? orderId : null,
                        message.GetValueOrDefault("message_type")?.S, claimed["trace_parent"].S);
                }

                var expired = await FailExpiredLastAttemptAsync(eventKey, due, cancellationToken);
                if (expired is not null)
                    Observe(expired, "FAILED");
            }
            query.ExclusiveStartKey = page.LastEvaluatedKey;
        } while (query.ExclusiveStartKey is { Count: > 0 });
        return null;
    }

    public async Task<bool> FinishAsync(OutboxLease lease, string? error, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var values = new Item
        {
            [":outbox"] = Text(DynamoDbOutbox.RecordType), [":processing"] = Text("PROCESSING"),
            [":token"] = Id(lease.Token), [":now"] = Timestamp(now)
        };

        string update;
        if (error is null)
        {
            values[":status"] = Text("PUBLISHED");
            update = "SET #status = :status, published_at = :now " +
                "REMOVE outbox_partition, outbox_position, processing_token, lease_expires_at, last_error_code";
        }
        else if (lease.Attempt >= MaxAttempts)
        {
            values[":failed"] = Text("FAILED");
            values[":failed_partition"] = Text(DynamoDbOutbox.Failed);
            values[":error"] = Text(error);
            update = "SET #status = :failed, outbox_partition = :failed_partition, outbox_position = message_id, " +
                "last_error_code = :error, failed_at = :now REMOVE processing_token, lease_expires_at";
        }
        else
        {
            values[":status"] = Text("PENDING");
            values[":next"] = Timestamp(now.AddSeconds(1 << (lease.Attempt - 1)));
            values[":error"] = Text(error);
            update = "SET #status = :status, outbox_position = :next, last_error_code = :error " +
                "REMOVE processing_token, lease_expires_at";
        }

        var saved = await TryUpdateAsync("record_type = :outbox AND #status = :processing " +
            "AND processing_token = :token AND lease_expires_at > :now", update, lease.EventKey, values,
            cancellationToken);
        if (saved is not null) Observe(saved, saved["status"].S);
        else OperationSignals.Record("outbox.publish", "lease_lost", attempt: lease.Attempt,
            correlation: new(lease.OrderId, lease.MessageId), logger: logger);
        return saved is not null;
    }

    public async Task<bool> ResumeAsync(Guid messageId, CancellationToken cancellationToken)
    {
        var query = FindWork(DynamoDbOutbox.Failed, "=", Id(messageId));
        do
        {
            var page = await client.QueryAsync(query, cancellationToken);
            foreach (var item in page.Items ?? [])
            {
                var updated = await TryUpdateAsync("record_type = :outbox AND #status = :failed AND message_id = :message_id",
                    "SET #status = :pending, attempt_count = :zero, outbox_partition = :due, outbox_position = :now " +
                    "REMOVE failed_at, last_error_code", item["event_key"].S, new()
                    {
                        [":outbox"] = Text(DynamoDbOutbox.RecordType), [":failed"] = Text("FAILED"),
                        [":message_id"] = Id(messageId), [":pending"] = Text("PENDING"), [":zero"] = Number(0),
                        [":due"] = Text(DynamoDbOutbox.Due), [":now"] = Timestamp(clock.GetUtcNow())
                    }, cancellationToken);
                if (updated is not null)
                {
                    OperationSignals.Record("outbox.publish", "resumed", "PENDING", correlation: new(MessageId: messageId), logger: logger);
                    return true;
                }
            }
            query.ExclusiveStartKey = page.LastEvaluatedKey;
        } while (query.ExclusiveStartKey is { Count: > 0 });
        return false;
    }

    private Task<Item?> FailExpiredLastAttemptAsync(string eventKey, AttributeValue now, CancellationToken cancellationToken) =>
        TryUpdateAsync("record_type = :outbox AND #status = :processing AND attempt_count >= :limit AND lease_expires_at <= :now",
            "SET #status = :failed, outbox_partition = :failed_partition, outbox_position = message_id, " +
            "last_error_code = :error, failed_at = :now REMOVE processing_token, lease_expires_at", eventKey, new()
            {
                [":outbox"] = Text(DynamoDbOutbox.RecordType), [":processing"] = Text("PROCESSING"),
                [":limit"] = Number(MaxAttempts), [":now"] = now, [":failed"] = Text("FAILED"),
                [":failed_partition"] = Text(DynamoDbOutbox.Failed), [":error"] = Text("PrazoDaUltimaTentativaExpirado")
            }, cancellationToken);

    private void Observe(Item item, string state)
    {
        var body = item["message"].M;
        OperationSignals.Outbox(state, ReadInteger(item["attempt_count"]),
            Guid.TryParse(body.GetValueOrDefault("order_id")?.S, out var order) ? order : null,
            ReadId(item["message_id"]), logger);
    }

    private QueryRequest FindWork(string partition, string comparison, AttributeValue position) => new()
    {
        TableName = table,
        IndexName = DynamoDbOutbox.Index,
        KeyConditionExpression = $"outbox_partition = :partition AND outbox_position {comparison} :position",
        ExpressionAttributeValues = new() { [":partition"] = Text(partition), [":position"] = position },
        Limit = 25
    };

    private async Task<Item?> TryUpdateAsync(string condition, string update, string eventKey, Item values,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await client.UpdateItemAsync(new UpdateItemRequest
            {
                TableName = table,
                Key = IntegrationEventDocument.Key(eventKey),
                ConditionExpression = condition,
                UpdateExpression = update,
                ExpressionAttributeNames = new() { ["#status"] = "status" },
                ExpressionAttributeValues = values,
                ReturnValues = ReturnValue.ALL_NEW
            }, cancellationToken);
            return response.Attributes;
        }
        catch (ConditionalCheckFailedException)
        {
            // The index can still contain an old key. Only the conditional write can acquire the item.
            return null;
        }
    }
}
