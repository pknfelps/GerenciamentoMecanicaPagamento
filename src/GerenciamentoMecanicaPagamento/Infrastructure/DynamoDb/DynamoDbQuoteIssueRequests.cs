using Amazon.DynamoDBv2.Model;
using GerenciamentoMecanica.Observability;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using static GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb.DynamoDbAttributes;

namespace GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

internal sealed partial class DynamoDbQuoteStore
{
    private const string IssueRecord = "QUOTE_ISSUE";

    public async Task<QuoteIssueStatus?> RegisterIssueRequestAsync(IssueQuoteRequest request, CancellationToken cancellationToken)
    {
        if (request.OrderId == Guid.Empty || request.OperationId == Guid.Empty || request.QuoteVersion <= HeadVersion)
            return null;

        var key = IssueKey(request.OrderId, request.OperationId);
        var current = await ReadIssueAsync(key, cancellationToken);
        if (current is not null)
            return current.Version == request.QuoteVersion ? current.Status : null;

        try
        {
            await client.PutItemAsync(new PutItemRequest
            {
                TableName = eventsTable,
                ConditionExpression = "attribute_not_exists(event_key)",
                Item = new()
                {
                    ["event_key"] = Text(key),
                    ["record_type"] = Text(IssueRecord),
                    ["order_id"] = Id(request.OrderId),
                    ["operation_id"] = Id(request.OperationId),
                    ["quote_version"] = Number(request.QuoteVersion),
                    ["status"] = Text(nameof(QuoteIssueStatus.Pending))
                }
            }, cancellationToken);
            return QuoteIssueStatus.Pending;
        }
        catch (ConditionalCheckFailedException)
        {
            current = await ReadIssueAsync(key, cancellationToken);
            return current?.Version == request.QuoteVersion ? current.Status : null;
        }
    }

    public async Task<QuoteIssueClosure?> TryCloseIssueAsync(Guid orderId, Guid operationId, DateTimeOffset closedAt,
        CancellationToken cancellationToken)
    {
        var key = IssueKey(orderId, operationId);
        var issue = await ReadIssueAsync(key, cancellationToken);
        if (issue is not { Status: QuoteIssueStatus.Pending })
            return RecoverClosure(issue, orderId, operationId);

        var outbox = DynamoDbOutbox.Pending(eventsTable, $"outbox#{key}#closed", "CATALOG_STOCK", closedAt, new()
        {
            ["message_type"] = Text("CompensateQuote"),
            ["schema_version"] = Number(1),
            ["order_id"] = Id(orderId),
            ["quote_version"] = Number(issue.Version),
            ["lock_operation_id"] = Id(operationId),
            ["closed_at"] = Timestamp(closedAt)
        });
        var messageId = ReadId(outbox.Put.Item["message_id"]);
        var closed = await WriteAsync(
        [
            new()
            {
                Update = new()
                {
                    TableName = eventsTable,
                    Key = IntegrationEventDocument.Key(key),
                    UpdateExpression = "SET #status = :closed, compensation_message_id = :message, closed_at = :at",
                    ConditionExpression = "#status = :pending AND quote_version = :version",
                    ExpressionAttributeNames = new() { ["#status"] = "status" },
                    ExpressionAttributeValues = new()
                    {
                        [":pending"] = Text(nameof(QuoteIssueStatus.Pending)),
                        [":closed"] = Text(nameof(QuoteIssueStatus.Closed)),
                        [":version"] = Number(issue.Version),
                        [":message"] = Id(messageId),
                        [":at"] = Timestamp(closedAt)
                    }
                }
            },
            new()
            {
                ConditionCheck = new()
                {
                    TableName = quotesTable,
                    Key = QuoteKey(orderId, issue.Version),
                    ConditionExpression = "attribute_not_exists(order_id)"
                }
            },
            new()
            {
                ConditionCheck = new()
                {
                    TableName = quotesTable,
                    Key = QuoteKey(orderId, HeadVersion),
                    ConditionExpression = "attribute_not_exists(latest_version) OR latest_version < :version",
                    ExpressionAttributeValues = new() { [":version"] = Number(issue.Version) }
                }
            },
            outbox
        ], cancellationToken);
        if (closed)
        {
            OperationSignals.Record("quote.compensate", "compensation_requested", orderId: orderId,
                messageId: messageId, operationId: operationId, quoteVersion: issue.Version, logger: logger);
            return new(new(orderId, issue.Version, operationId), messageId);
        }

        return RecoverClosure(await ReadIssueAsync(key, cancellationToken), orderId, operationId);
    }

    private TransactWriteItem MarkIssueIssued(Quote quote) => new()
    {
        Update = new()
        {
            TableName = eventsTable,
            Key = IntegrationEventDocument.Key(IssueKey(quote.OrderId, quote.LockOperationId)),
            UpdateExpression = "SET #status = :issued, record_type = :type, order_id = :order, operation_id = :operation, quote_version = :version",
            ConditionExpression = "attribute_not_exists(event_key) OR (#status = :pending AND quote_version = :version)",
            ExpressionAttributeNames = new() { ["#status"] = "status" },
            ExpressionAttributeValues = new()
            {
                [":issued"] = Text(nameof(QuoteIssueStatus.Issued)),
                [":pending"] = Text(nameof(QuoteIssueStatus.Pending)),
                [":type"] = Text(IssueRecord),
                [":order"] = Id(quote.OrderId),
                [":operation"] = Id(quote.LockOperationId),
                [":version"] = Number(quote.Version)
            }
        }
    };

    private async Task<RegisteredIssue?> ReadIssueAsync(string key, CancellationToken cancellationToken)
    {
        var response = await client.GetItemAsync(new GetItemRequest
        {
            TableName = eventsTable,
            Key = IntegrationEventDocument.Key(key),
            ConsistentRead = true
        }, cancellationToken);
        var item = response.Item;
        if (item is not { Count: > 0 })
            return null;

        var status = Enum.Parse<QuoteIssueStatus>(item["status"].S);
        return new(ReadInteger(item["quote_version"]), status,
            status == QuoteIssueStatus.Closed ? ReadId(item["compensation_message_id"]) : null);
    }

    private static QuoteIssueClosure? RecoverClosure(RegisteredIssue? issue, Guid orderId, Guid operationId) =>
        issue is { Status: QuoteIssueStatus.Closed, MessageId: Guid messageId }
            ? new(new(orderId, issue.Version, operationId), messageId)
            : null;

    private static string IssueKey(Guid orderId, Guid operationId) => $"quote-issue#{orderId:D}#{operationId:D}";

    private sealed record RegisteredIssue(int Version, QuoteIssueStatus Status, Guid? MessageId);
}
