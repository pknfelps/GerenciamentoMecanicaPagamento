using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using GerenciamentoMecanicaPagamento.Infrastructure.Observability;
using static GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb.DynamoDbAttributes;

namespace GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

internal sealed class DynamoDbQuoteWaitReader(IAmazonDynamoDB client, string table, TimeProvider clock, int pageSize = 100)
    : IQuoteWaitReader
{
    internal const string Index = "QuoteDecisionWait";
    internal const string PartitionAttribute = "awaiting_partition";
    internal const string Partition = "AWAITING_DECISION";

    public async Task<QuoteWaitSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        long count = 0;
        DateTimeOffset? oldest = null;
        Dictionary<string, AttributeValue>? cursor = null;
        var seen = new HashSet<(Guid, int)>();
        do
        {
            var page = await client.QueryAsync(new QueryRequest
            {
                TableName = table, IndexName = Index, KeyConditionExpression = "#partition = :partition",
                ExpressionAttributeNames = new() { ["#partition"] = PartitionAttribute, ["#version"] = "version" },
                ExpressionAttributeValues = new() { [":partition"] = Text(Partition) },
                ProjectionExpression = "order_id, #version, issued_at", Limit = pageSize, ExclusiveStartKey = cursor,
                ConsistentRead = false
            }, cancellationToken);
            foreach (var candidate in page.Items)
            {
                var id = ReadId(candidate["order_id"]);
                var version = ReadInteger(candidate["version"]);
                if (version <= 0 || !seen.Add((id, version))) continue;
                var issued = await ReadAwaitingIssuedAtAsync(id, version, cancellationToken);
                if (issued is null) continue;

                count++;
                if (oldest is null || issued < oldest) oldest = issued;
            }
            cursor = page.LastEvaluatedKey;
        } while (cursor is { Count: > 0 });
        return new(count, oldest, clock.GetUtcNow());
    }

    private async Task<DateTimeOffset?> ReadAwaitingIssuedAtAsync(Guid orderId, int version, CancellationToken cancellationToken)
    {
        // Discard an already-decided entry while its GSI deletion is still propagating.
        var response = await client.GetItemAsync(new GetItemRequest
        {
            TableName = table, Key = new() { ["order_id"] = Id(orderId), ["version"] = Number(version) },
            ConsistentRead = true, ProjectionExpression = "#status, issued_at, #decision.#recorded",
            ExpressionAttributeNames = new() { ["#status"] = "status", ["#decision"] = "decision", ["#recorded"] = "recorded_at" }
        }, cancellationToken);
        var item = response.Item;
        if (item is not { Count: > 0 } || item.GetValueOrDefault("status")?.S != Partition || item.ContainsKey("decision"))
            return null;

        var issued = ReadTimestamp(item["issued_at"]);
        if (issued == DateTimeOffset.MinValue || issued == DateTimeOffset.MaxValue)
            throw new InvalidOperationException("Data de emissão inválida na versão do orçamento.");
        return issued;
    }
}
