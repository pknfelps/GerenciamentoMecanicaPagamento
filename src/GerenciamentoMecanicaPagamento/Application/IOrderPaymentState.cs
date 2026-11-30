namespace GerenciamentoMecanicaPagamento.Application;

public sealed record OrderPaymentState(string Status, int? ApprovedQuoteVersion);

public interface IOrderPaymentState
{
    Task<OrderPaymentState?> ReadPaymentStateAsync(Guid orderId, CancellationToken cancellationToken);
}
