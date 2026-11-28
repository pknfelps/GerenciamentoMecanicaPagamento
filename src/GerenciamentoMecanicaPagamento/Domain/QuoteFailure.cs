namespace GerenciamentoMecanicaPagamento.Domain;

public enum QuoteFailureKind { InvalidRequest, NotFound, Forbidden, Conflict, InvalidReservation }

public sealed class QuoteFailure(QuoteFailureKind kind, string message) : Exception(message)
{
    public QuoteFailureKind Kind { get; } = kind;
}
