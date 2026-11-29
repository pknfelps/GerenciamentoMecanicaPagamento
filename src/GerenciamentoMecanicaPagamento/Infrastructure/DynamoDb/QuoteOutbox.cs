using Amazon.DynamoDBv2.Model;
using GerenciamentoMecanicaPagamento.Domain;
using static GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb.DynamoDbAttributes;

namespace GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

internal static class QuoteOutbox
{
    public static TransactWriteItem Pending(string table, Quote quote)
    {
        var prefix = $"outbox#quote#{quote.OrderId:D}#{quote.Version}";
        var message = new Dictionary<string, AttributeValue>
        {
            ["schema_version"] = Number(1),
            ["order_id"] = Id(quote.OrderId),
            ["quote_version"] = Number(quote.Version)
        };
        string key;
        string destination;
        DateTimeOffset createdAt;
        if (quote.Decision is { } decision)
        {
            key = $"{prefix}#decision";
            destination = decision.Type == QuoteDecisionType.Approve ? "OS" : "CATALOG_STOCK";
            createdAt = decision.RecordedAt;
            message["message_type"] = Text(decision.Type switch
            {
                QuoteDecisionType.Approve => "QuoteApproved",
                QuoteDecisionType.Reject => "QuoteRejected",
                QuoteDecisionType.RequestChanges => "QuoteChangesRequested",
                _ => throw new ArgumentOutOfRangeException(nameof(quote))
            });
            message["decided_at"] = Timestamp(createdAt);
            if (decision.Type != QuoteDecisionType.Approve)
                message["lock_operation_id"] = Id(quote.LockOperationId);
        }
        else
        {
            key = $"{prefix}#issued";
            destination = "OS";
            createdAt = quote.IssuedAt;
            message["message_type"] = Text("QuoteIssued");
            message["issued_at"] = Timestamp(createdAt);
            message["operation_id"] = Id(quote.LockOperationId);
        }

        return DynamoDbOutbox.Pending(table, key, destination, createdAt, message);
    }
}
