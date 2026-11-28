namespace GerenciamentoMecanicaPagamento.Domain;

public enum QuoteItemType { Service, Material }
public enum QuoteStatus { AwaitingDecision, Approved, Rejected, ChangesRequested }
public enum QuoteDecisionType { Approve, Reject, RequestChanges }

public sealed record QuoteItem(QuoteItemType Type, Guid ResourceId, string Description, int Quantity,
    decimal UnitPrice, decimal Subtotal, decimal? ReferenceHours = null, decimal? ReferenceHourlyRate = null);

public sealed record QuoteDecision(Guid CustomerId, QuoteDecisionType Type, DateTimeOffset RecordedAt, string? Comment);

public sealed record Quote
{
    public Guid OrderId { get; }
    public int Version { get; }
    public Guid LockOperationId { get; }
    public DateTimeOffset IssuedAt { get; }
    public string Currency => "BRL";
    public IReadOnlyList<QuoteItem> Items { get; }
    public decimal Total { get; }
    public QuoteStatus Status { get; private init; }
    public QuoteDecision? Decision { get; private init; }

    internal Quote(Guid orderId, int version, Guid lockOperationId, DateTimeOffset issuedAt, IEnumerable<QuoteItem> items)
    {
        OrderId = orderId;
        Version = version;
        LockOperationId = lockOperationId;
        IssuedAt = issuedAt;
        Items = Array.AsReadOnly(items.ToArray());
        Total = Items.Sum(item => item.Subtotal);
        Status = QuoteStatus.AwaitingDecision;
    }

    internal Quote Decide(Guid customerId, QuoteDecisionType type, string? comment, DateTimeOffset recordedAt)
    {
        if (Decision is not null)
        {
            if (Decision.CustomerId == customerId && Decision.Type == type && Decision.Comment == comment)
                return this;

            throw new QuoteFailure(QuoteFailureKind.Conflict, "A versão do orçamento já recebeu outra decisão.");
        }

        var status = type switch
        {
            QuoteDecisionType.Approve => QuoteStatus.Approved,
            QuoteDecisionType.Reject => QuoteStatus.Rejected,
            QuoteDecisionType.RequestChanges => QuoteStatus.ChangesRequested,
            _ => throw new QuoteFailure(QuoteFailureKind.InvalidRequest, "Decisão inválida.")
        };
        return this with { Status = status, Decision = new(customerId, type, recordedAt, comment) };
    }
}
