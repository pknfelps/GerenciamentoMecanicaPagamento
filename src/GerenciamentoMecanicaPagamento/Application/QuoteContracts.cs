using GerenciamentoMecanicaPagamento.Domain;

namespace GerenciamentoMecanicaPagamento.Application;

public sealed record IssueQuoteRequest(Guid OrderId, int QuoteVersion, Guid OperationId);
public enum QuoteIssueStatus { Pending, Issued, Closed }

public sealed record QuoteIssueClosure(IssueQuoteRequest Request, Guid MessageId);

public sealed record DecideQuoteRequest(Guid OrderId, int QuoteVersion, Guid CustomerId, QuoteDecisionType Type, string? Comment = null);

public enum ReservationStatus { Editable, Locked, Completed, Released }

public sealed record ReservedService(Guid ServiceId, string Description, int Quantity, decimal Hours, decimal PricePerHour);
public sealed record ReservedMaterial(Guid MaterialId, string Name, int Quantity, decimal UnitPrice);

public sealed record OrderReservation(Guid OrderId, ReservationStatus Status, Guid? LockOperationId,
    IReadOnlyList<ReservedService> Services, IReadOnlyList<ReservedMaterial> Materials);

public interface IReservationReader
{
    Task<OrderReservation?> GetAsync(Guid orderId, CancellationToken cancellationToken);
}

public enum OrderCustomerAccess { Allowed, NotFound, Inactive }

public interface IOrderCustomerAccess
{
    // NotFound covers missing orders and orders owned by another customer.
    Task<OrderCustomerAccess> CheckAsync(Guid orderId, Guid customerId, CancellationToken cancellationToken);
}

public interface IQuoteStore
{
    Task<Quote?> FindAsync(Guid orderId, int version, CancellationToken cancellationToken);

    Task<Quote?> FindLatestAsync(Guid orderId, CancellationToken cancellationToken);

    Task<QuoteIssueStatus?> RegisterIssueRequestAsync(IssueQuoteRequest request, CancellationToken cancellationToken);

    Task<QuoteIssueClosure?> TryCloseIssueAsync(Guid orderId, Guid operationId, DateTimeOffset closedAt,
        CancellationToken cancellationToken);

    // Conditionally insert the version and its QuoteIssued outbox entry in one transaction.
    // The latest issued version must still match the expected value and have status ChangesRequested, if it exists.
    Task<bool> TryIssueAsync(Quote quote, int? expectedLatestVersion, CancellationToken cancellationToken, Guid? messageId = null);

    // Update only the latest version while it awaits a decision. Save the decision event in the same transaction.
    Task<bool> TryDecideAsync(Quote quote, CancellationToken cancellationToken);
}
