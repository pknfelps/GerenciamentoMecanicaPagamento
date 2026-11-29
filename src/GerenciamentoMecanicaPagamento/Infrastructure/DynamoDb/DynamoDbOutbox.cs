using Amazon.DynamoDBv2.Model;
using static GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb.DynamoDbAttributes;

namespace GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

internal static class DynamoDbOutbox
{
    public static TransactWriteItem Pending(string table, string key, string destination, DateTimeOffset createdAt,
        Dictionary<string, AttributeValue> message)
    {
        message["message_id"] = Id(Guid.NewGuid());
        return new()
        {
            Put = new()
            {
                TableName = table,
                ConditionExpression = "attribute_not_exists(event_key)",
                Item = new()
                {
                    ["event_key"] = Text(key),
                    ["message_id"] = message["message_id"],
                    ["record_type"] = Text("OUTBOX"),
                    ["status"] = Text("PENDING"),
                    ["destination"] = Text(destination),
                    ["created_at"] = Timestamp(createdAt),
                    ["attempt_count"] = Number(0),
                    ["message"] = new() { M = message }
                }
            }
        };
    }
}
