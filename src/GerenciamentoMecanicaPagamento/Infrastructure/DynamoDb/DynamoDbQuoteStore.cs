using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using static GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb.DynamoDbAttributes;

namespace GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

internal sealed class DynamoDbQuoteStore(IAmazonDynamoDB client, string quotesTable, string eventsTable) : IQuoteStore
{
    // Version zero is reserved for the conditional write guard, never returned as a quote.
    private const int HeadVersion = 0;

    public async Task<Quote?> FindAsync(Guid orderId, int version, CancellationToken cancellationToken)
    {
        if (version <= HeadVersion)
            return null;

        var response = await client.GetItemAsync(new GetItemRequest
        {
            TableName = quotesTable,
            Key = QuoteKey(orderId, version),
            ConsistentRead = true
        }, cancellationToken);
        return response.Item is { Count: > 0 } ? QuoteDocument.Read(response.Item) : null;
    }

    public async Task<Quote?> FindLatestAsync(Guid orderId, CancellationToken cancellationToken)
    {
        var response = await client.QueryAsync(new QueryRequest
        {
            TableName = quotesTable,
            KeyConditionExpression = "order_id = :order_id AND version > :head",
            ExpressionAttributeValues = new()
            {
                [":order_id"] = Id(orderId),
                [":head"] = Number(HeadVersion)
            },
            ConsistentRead = true,
            ScanIndexForward = false,
            Limit = 1
        }, cancellationToken);
        return response.Items is { Count: > 0 } ? QuoteDocument.Read(response.Items[0]) : null;
    }

    public Task<bool> TryIssueAsync(Quote quote, int? expectedLatestVersion, CancellationToken cancellationToken)
    {
        if (quote.Status != QuoteStatus.AwaitingDecision || expectedLatestVersion is <= HeadVersion ||
            quote.Version <= (expectedLatestVersion ?? HeadVersion))
            return Task.FromResult(false);

        var head = new Update
        {
            TableName = quotesTable,
            Key = QuoteKey(quote.OrderId, HeadVersion),
            UpdateExpression = "SET latest_version = :next",
            ConditionExpression = "attribute_not_exists(latest_version)",
            ExpressionAttributeValues = new() { [":next"] = Number(quote.Version) }
        };
        var writes = new List<TransactWriteItem> { new() { Update = head } };
        if (expectedLatestVersion is int previous)
        {
            head.ConditionExpression = "latest_version = :previous";
            head.ExpressionAttributeValues[":previous"] = Number(previous);
            writes.Add(new()
            {
                ConditionCheck = new()
                {
                    TableName = quotesTable,
                    Key = QuoteKey(quote.OrderId, previous),
                    ConditionExpression = "#status = :changes_requested AND lock_operation_id <> :lock",
                    ExpressionAttributeNames = new() { ["#status"] = "status" },
                    ExpressionAttributeValues = new()
                    {
                        [":changes_requested"] = Text(QuoteDocument.Status(QuoteStatus.ChangesRequested)),
                        [":lock"] = Id(quote.LockOperationId)
                    }
                }
            });
        }

        writes.Add(new()
        {
            Put = new()
            {
                TableName = quotesTable,
                Item = QuoteDocument.Write(quote),
                ConditionExpression = "attribute_not_exists(order_id)"
            }
        });
        writes.Add(QuoteOutbox.Pending(eventsTable, quote));
        return WriteAsync(writes, cancellationToken);
    }

    public Task<bool> TryDecideAsync(Quote quote, CancellationToken cancellationToken)
    {
        if (quote.Decision is not { } decision || quote.Version <= HeadVersion)
            return Task.FromResult(false);

        return WriteAsync(
        [
            new()
            {
                ConditionCheck = new()
                {
                    TableName = quotesTable,
                    Key = QuoteKey(quote.OrderId, HeadVersion),
                    ConditionExpression = "latest_version = :version",
                    ExpressionAttributeValues = new() { [":version"] = Number(quote.Version) }
                }
            },
            new()
            {
                Update = new()
                {
                    TableName = quotesTable,
                    Key = QuoteKey(quote.OrderId, quote.Version),
                    ConditionExpression = "#status = :awaiting AND attribute_not_exists(decision) AND lock_operation_id = :lock",
                    UpdateExpression = "SET #status = :decided, decision = :decision",
                    ExpressionAttributeNames = new() { ["#status"] = "status" },
                    ExpressionAttributeValues = new()
                    {
                        [":awaiting"] = Text(QuoteDocument.Status(QuoteStatus.AwaitingDecision)),
                        [":decided"] = Text(QuoteDocument.Status(quote.Status)),
                        [":decision"] = QuoteDocument.WriteDecision(decision),
                        [":lock"] = Id(quote.LockOperationId)
                    }
                }
            },
            QuoteOutbox.Pending(eventsTable, quote)
        ], cancellationToken);
    }

    private async Task<bool> WriteAsync(List<TransactWriteItem> writes, CancellationToken cancellationToken)
    {
        var request = new TransactWriteItemsRequest
        {
            TransactItems = writes,
            ClientRequestToken = Guid.NewGuid().ToString("D")
        };

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await client.TransactWriteItemsAsync(request, cancellationToken);
                return true;
            }
            catch (TransactionCanceledException e) when (QuoteConditionFailed(e, writes.Count - 1))
            {
                return false;
            }
            catch (TransactionCanceledException e) when (attempt < 3 &&
                e.CancellationReasons?.Any(reason => reason.Code == "TransactionConflict") == true &&
                e.CancellationReasons.All(reason => reason.Code is "None" or "TransactionConflict"))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(20, 50) * attempt), cancellationToken);
            }
        }
    }

    private static bool QuoteConditionFailed(TransactionCanceledException error, int outboxIndex) =>
        error.CancellationReasons is { } reasons &&
        reasons.Take(outboxIndex).Any(reason => reason.Code == "ConditionalCheckFailed") &&
        reasons.All(reason => reason.Code is "None" or "ConditionalCheckFailed");

    private static Dictionary<string, AttributeValue> QuoteKey(Guid orderId, int version) => new()
    {
        ["order_id"] = Id(orderId),
        ["version"] = Number(version)
    };
}
