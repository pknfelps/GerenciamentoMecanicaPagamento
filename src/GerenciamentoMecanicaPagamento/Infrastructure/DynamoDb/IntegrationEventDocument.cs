using Amazon.DynamoDBv2.Model;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using static GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb.DynamoDbAttributes;
using DbItem = System.Collections.Generic.Dictionary<string, Amazon.DynamoDBv2.Model.AttributeValue>;

namespace GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

internal static class IntegrationEventDocument
{
    public const string RecordType = "PROVIDER_NOTIFICATION";

    public static DbItem Key(string eventKey) => new() { ["event_key"] = Text(eventKey) };

    public static DbItem Pending(ProviderNotification notification, DateTimeOffset receivedAt)
    {
        var item = new DbItem
        {
            ["event_key"] = Text(notification.EventKey),
            ["record_type"] = Text(RecordType),
            ["provider"] = Text(notification.Provider),
            ["resource_type"] = Text(notification.ResourceType),
            ["resource_id"] = Text(notification.ResourceId),
            ["action"] = Text(notification.Action),
            ["received_at"] = Timestamp(receivedAt),
            ["status"] = Text("PENDING"),
            ["attempt_count"] = Number(0),
            ["cycle_attempt_count"] = Number(0),
            ["notification_partition"] = Text(RecordType),
            ["notification_due_at"] = Timestamp(receivedAt)
        };
        if (notification.ProviderEventId is not null)
            item["provider_event_id"] = Text(notification.ProviderEventId);
        return item;
    }

    public static IntegrationEvent? Read(DbItem? item)
    {
        if (item?.GetValueOrDefault("record_type")?.S != RecordType)
            return null;

        var status = item["status"].S switch
        {
            "PENDING" => IntegrationEventStatus.Pending,
            "PROCESSING" => IntegrationEventStatus.Processing,
            "PROCESSED" => IntegrationEventStatus.Processed,
            "FAILED" => IntegrationEventStatus.Failed,
            var name => throw new InvalidOperationException($"Estado de notificação desconhecido ({name}).")
        };
        return new IntegrationEvent(item["event_key"].S, item["provider"].S, item.GetValueOrDefault("provider_event_id")?.S,
            item["resource_type"].S, item["resource_id"].S, item["action"].S, ReadTimestamp(item["received_at"]), status,
            ReadInteger(item["attempt_count"]), ReadOptionalTime(item, "last_attempt_at"), ReadOptionalId(item, "charge_id"),
            ReadOptionalTime(item, "processed_at"), ReadOptionalId(item, "processing_token"),
            ReadOptionalTime(item, "lease_expires_at"), item.GetValueOrDefault("last_error_code")?.S,
            item.TryGetValue("cycle_attempt_count", out var cycle) ? ReadInteger(cycle) : 0);
    }

    public static Update Finish(string table, NotificationLease lease, DateTimeOffset now, Guid? chargeId, string? errorCode = null,
        bool retryable = false, ChargeProvider? provider = null, DateTimeOffset? retryAt = null)
    {
        var names = new Dictionary<string, string> { ["#status"] = "status" };
        var values = new DbItem
        {
            [":notification"] = Text(RecordType),
            [":processing"] = Text("PROCESSING"),
            [":token"] = Id(lease.ProcessingToken),
            [":now"] = Timestamp(now),
            [":status"] = Text(errorCode is null ? "PROCESSED" : retryable ? "PENDING" : "FAILED")
        };

        var condition = "record_type = :notification AND #status = :processing AND processing_token = :token AND lease_expires_at > :now";
        if (provider is not null)
        {
            condition += " AND #provider = :provider AND resource_id = :resource";
            names["#provider"] = "provider";
            values[":provider"] = Text(provider.Name);
            values[":resource"] = Text(provider.ResourceId!);
        }

        var assignments = "#status = :status";
        if (errorCode is null)
            assignments += ", processed_at = :now";
        else
        {
            assignments += ", last_error_code = :error";
            values[":error"] = Text(errorCode);
        }

        if (chargeId is Guid id)
        {
            condition += " AND (attribute_not_exists(charge_id) OR charge_id = :charge)";
            assignments += ", charge_id = :charge";
            values[":charge"] = Id(id);
        }

        var removing = "processing_token, lease_expires_at";
        if (retryable && errorCode is not null)
        {
            assignments += ", notification_partition = :notification, notification_due_at = :due";
            values[":due"] = Timestamp(retryAt ?? now);
        }
        else
            removing += ", notification_partition, notification_due_at";

        return new Update
        {
            TableName = table,
            Key = Key(lease.EventKey),
            ConditionExpression = condition,
            UpdateExpression = $"SET {assignments} REMOVE {removing}",
            ExpressionAttributeNames = names,
            ExpressionAttributeValues = values
        };
    }

    public static bool OwnsLease(IntegrationEvent? notification, NotificationLease lease, DateTimeOffset now) =>
        notification is { Status: IntegrationEventStatus.Processing } &&
        notification.ProcessingToken == lease.ProcessingToken && notification.LeaseExpiresAt > now;

    private static DateTimeOffset? ReadOptionalTime(DbItem item, string key) =>
        item.TryGetValue(key, out var value) ? ReadTimestamp(value) : null;

    private static Guid? ReadOptionalId(DbItem item, string key) =>
        item.TryGetValue(key, out var value) ? ReadId(value) : null;
}
