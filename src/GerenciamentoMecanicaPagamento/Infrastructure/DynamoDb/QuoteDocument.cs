using Amazon.DynamoDBv2.Model;
using GerenciamentoMecanicaPagamento.Domain;
using static GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb.DynamoDbAttributes;

namespace GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

internal static class QuoteDocument
{
    public static Dictionary<string, AttributeValue> Write(Quote quote) => new()
    {
        ["order_id"] = Id(quote.OrderId),
        ["version"] = Number(quote.Version),
        ["lock_operation_id"] = Id(quote.LockOperationId),
        ["issued_at"] = Timestamp(quote.IssuedAt),
        ["currency"] = Text(quote.Currency),
        ["items"] = new() { L = quote.Items.Select(WriteItem).ToList() },
        ["total"] = Number(quote.Total),
        ["status"] = Text(Status(quote.Status)),
        [DynamoDbQuoteWaitReader.PartitionAttribute] = Text(DynamoDbQuoteWaitReader.Partition)
    };

    public static Quote Read(Dictionary<string, AttributeValue> item)
    {
        var quote = new Quote(ReadId(item["order_id"]), ReadInteger(item["version"]),
            ReadId(item["lock_operation_id"]), ReadTimestamp(item["issued_at"]), item["items"].L.Select(ReadItem));
        if (quote.Currency != item["currency"].S || quote.Total != ReadNumber(item["total"]))
            throw new InvalidOperationException("O total ou a moeda do orçamento armazenado não corresponde à proposta.");

        var status = item["status"].S;
        if (status == Status(QuoteStatus.AwaitingDecision))
            return quote;

        var type = status switch
        {
            "APPROVED" => QuoteDecisionType.Approve,
            "REJECTED" => QuoteDecisionType.Reject,
            "CHANGES_REQUESTED" => QuoteDecisionType.RequestChanges,
            _ => throw new InvalidOperationException($"Estado de orçamento desconhecido: {status}.")
        };
        var decision = item["decision"].M;
        return quote.Decide(ReadId(decision["customer_id"]), type, decision.GetValueOrDefault("comment")?.S,
            ReadTimestamp(decision["recorded_at"]));
    }

    public static AttributeValue WriteDecision(QuoteDecision decision)
    {
        var fields = new Dictionary<string, AttributeValue>
        {
            ["customer_id"] = Id(decision.CustomerId),
            ["recorded_at"] = Timestamp(decision.RecordedAt)
        };
        if (decision.Comment is not null)
            fields["comment"] = Text(decision.Comment);
        return new() { M = fields };
    }

    public static string Status(QuoteStatus status) => status switch
    {
        QuoteStatus.AwaitingDecision => "AWAITING_DECISION",
        QuoteStatus.Approved => "APPROVED",
        QuoteStatus.Rejected => "REJECTED",
        QuoteStatus.ChangesRequested => "CHANGES_REQUESTED",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    private static AttributeValue WriteItem(QuoteItem item)
    {
        var fields = new Dictionary<string, AttributeValue>
        {
            ["type"] = Text(item.Type == QuoteItemType.Service ? "SERVICE" : "MATERIAL"),
            ["resource_id"] = Id(item.ResourceId),
            ["description"] = Text(item.Description),
            ["quantity"] = Number(item.Quantity),
            ["unit_price"] = Number(item.UnitPrice),
            ["subtotal"] = Number(item.Subtotal)
        };
        if (item.ReferenceHours is { } hours)
            fields["reference_hours"] = Number(hours);
        if (item.ReferenceHourlyRate is { } rate)
            fields["reference_hourly_rate"] = Number(rate);
        return new() { M = fields };
    }

    private static QuoteItem ReadItem(AttributeValue attribute)
    {
        var item = attribute.M;
        var type = item["type"].S switch
        {
            "SERVICE" => QuoteItemType.Service,
            "MATERIAL" => QuoteItemType.Material,
            var unknown => throw new InvalidOperationException($"Tipo de item de orçamento desconhecido: {unknown}.")
        };
        return new(type, ReadId(item["resource_id"]), item["description"].S, ReadInteger(item["quantity"]),
            ReadNumber(item["unit_price"]), ReadNumber(item["subtotal"]),
            ReadOptionalNumber(item, "reference_hours"), ReadOptionalNumber(item, "reference_hourly_rate"));
    }

    private static decimal? ReadOptionalNumber(Dictionary<string, AttributeValue> item, string field) =>
        item.TryGetValue(field, out var attribute) ? ReadNumber(attribute) : null;
}
