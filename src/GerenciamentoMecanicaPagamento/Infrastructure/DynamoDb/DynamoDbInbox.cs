using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using static GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb.DynamoDbAttributes;

namespace GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

internal sealed class DynamoDbInbox(IAmazonDynamoDB client, string table)
{
    private const string RecordType = "INBOX";

    public async Task<bool> ContainsAsync(Guid messageId, CancellationToken cancellationToken)
    {
        var item = await client.GetItemAsync(new GetItemRequest
        {
            TableName = table,
            Key = IntegrationEventDocument.Key(Key(messageId)),
            ConsistentRead = true
        }, cancellationToken);
        return item.Item?.GetValueOrDefault("record_type")?.S == RecordType;
    }

    public async Task RecordAsync(Guid messageId, Guid orderId, CancellationToken cancellationToken)
    {
        var write = PutReceipt(table, messageId, orderId).Put;
        try
        {
            await client.PutItemAsync(new PutItemRequest
            {
                TableName = write.TableName,
                Item = write.Item,
                ConditionExpression = write.ConditionExpression
            }, cancellationToken);
        }
        catch (ConditionalCheckFailedException)
        {
            if (!await ContainsAsync(messageId, cancellationToken))
                throw;
        }
    }

    internal static TransactWriteItem PutReceipt(string table, Guid messageId, Guid orderId) => new()
    {
        Put = new()
        {
            TableName = table,
            ConditionExpression = "attribute_not_exists(event_key)",
            Item = new()
            {
                ["event_key"] = Text(Key(messageId)), ["record_type"] = Text(RecordType),
                ["message_id"] = Id(messageId), ["order_id"] = Id(orderId)
            }
        }
    };

    private static string Key(Guid messageId) => $"inbox#{messageId:D}";
}
