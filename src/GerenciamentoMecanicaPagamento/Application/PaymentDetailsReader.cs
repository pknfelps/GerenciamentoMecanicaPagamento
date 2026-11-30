using GerenciamentoMecanicaPagamento.Domain;

namespace GerenciamentoMecanicaPagamento.Application;

internal sealed record PaymentDetailsSnapshot(Quote? Quote, Charge? Charge, Payment? Payment);

internal sealed class PaymentDetailsReader(IQuoteStore quotes, IPaymentLedger ledger)
{
    internal async Task<PaymentDetailsSnapshot> GetAsync(Guid orderId, CancellationToken cancellationToken)
    {
        var charge = await ledger.FindCurrentChargeAsync(orderId, cancellationToken);
        if (charge is null)
        {
            // An approved quote is terminal, so it remains the latest version until a charge exists.
            var latest = await quotes.FindLatestAsync(orderId, cancellationToken);
            return new(latest, null, null);
        }

        if (charge.OrderId != orderId)
            throw new InvalidOperationException("A cobrança vigente pertence a outra OS.");

        var quote = await quotes.FindAsync(orderId, charge.QuoteVersion, cancellationToken);
        if (quote is null || quote.Status != QuoteStatus.Approved || quote.OrderId != orderId ||
            quote.Total != charge.Amount || quote.Currency != charge.Currency)
            throw new InvalidOperationException("A cobrança vigente diverge do orçamento aprovado.");

        if (charge.Status != ChargeStatus.Paid)
            return new(quote, charge, null);

        if (string.IsNullOrWhiteSpace(charge.ConfirmedPaymentId))
            throw new InvalidOperationException("A cobrança quitada não tem referência ao pagamento.");

        var payment = await ledger.FindPaymentAsync(charge.ChargeId, charge.ConfirmedPaymentId, cancellationToken);
        if (payment is not { Status: PaymentStatus.Approved, ApprovedAt: not null } ||
            payment.ChargeId != charge.ChargeId || payment.Amount != charge.Amount || payment.Currency != charge.Currency)
            throw new InvalidOperationException("O pagamento confirmado está indisponível.");

        return new(quote, charge, payment);
    }
}
