using Amazon.Runtime;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;

namespace GerenciamentoMecanicaPagamento.Infrastructure;

internal static class ChargeRefundCommand
{
    internal static async Task<int> RunAsync(string[] args, IServiceProvider services)
    {
        if (args is not ["--refund-charge", var rawId] || !Guid.TryParseExact(rawId, "D", out var chargeId) || chargeId == Guid.Empty)
        {
            Console.Error.WriteLine("Informe o charge_id no formato UUID após --refund-charge.");
            return 2;
        }

        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        try
        {
            if (services.GetService<IPaymentProvider>() is not { } provider)
            {
                Console.Error.WriteLine("Configure o provedor de pagamentos para executar a devolução.");
                return 1;
            }

            var result = await RefundAsync(chargeId, services.GetRequiredService<IPaymentLedger>(), provider, budget.Token);
            if (result is null)
            {
                Console.Error.WriteLine("A cobrança não é elegível para devolução ou o provedor ainda não a confirmou.");
                return 1;
            }

            Console.WriteLine($"Devolução {result.Refund!.ProviderRefundId} confirmada para a cobrança {chargeId:D}.");
            return 0;
        }
        catch (Exception error) when (error is AmazonServiceException or AmazonClientException or HttpRequestException
            or InvalidOperationException or OperationCanceledException)
        {
            Console.Error.WriteLine($"Não foi possível confirmar a devolução de {chargeId:D}. Tipo {error.GetType().Name}.");
            return 1;
        }
    }

    internal static async Task<Charge?> RefundAsync(Guid chargeId, IPaymentLedger ledger, IPaymentProvider provider,
        CancellationToken cancellationToken)
    {
        var charge = await ledger.FindChargeAsync(chargeId, cancellationToken);
        if (charge is { Status: ChargeStatus.Refunded, Refund.ProviderRefundId: not null })
            return charge;
        if (charge is not { Provider: { Name: "mercado-pago", ResourceId: { Length: > 0 } resource }, ConfirmedPaymentId: null } ||
            await ledger.FindCurrentChargeAsync(charge.OrderId, cancellationToken) is not
                { Status: ChargeStatus.Paid, ConfirmedPaymentId: { Length: > 0 } originalPaymentId,
                    Provider: { Name: "mercado-pago", ResourceId: { Length: > 0 } originalResource } } original ||
            original.ChargeId == chargeId || originalResource == resource || original.QuoteVersion != charge.QuoteVersion)
            return null;

        var reviewed = (await ledger.ListPaymentsAsync(chargeId, cancellationToken))
            .Where(payment => payment.Status == PaymentStatus.ReviewRequired &&
                (charge.Refund is null || payment.ProviderPaymentId == charge.Refund.ProviderPaymentId))
            .Take(2).ToArray();
        if (reviewed is not [var excess] || excess.ProviderPaymentId == originalPaymentId ||
            excess.Amount != charge.Amount || excess.Currency != charge.Currency)
            return null;

        var observed = await provider.GetAsync(resource, cancellationToken);
        if (charge.Refund is { } prior && RefundVerification.ReadConfirmed(charge, prior, observed) is { } confirmed)
            return await ledger.ConfirmRefundAsync(chargeId, prior.OperationId, resource, confirmed.RefundId, confirmed.Amount,
                cancellationToken);

        if (!RefundVerification.IsFullUnrefundedCredit(charge, observed, excess.ProviderPaymentId))
            return null;
        var settledOrder = await provider.GetAsync(originalResource, cancellationToken);
        if (!RefundVerification.IsFullUnrefundedCredit(original, settledOrder, originalPaymentId))
            return null;

        var prepared = await ledger.PrepareVerifiedRefundAsync(chargeId, excess.ProviderPaymentId, cancellationToken);
        if (prepared?.Refund is not { } request)
            return null;
        if (request.ProviderRefundId is not null)
            return prepared;

        try
        {
            await provider.RefundAsync(resource, request.OperationId.ToString("D"), cancellationToken);
        }
        catch (HttpRequestException)
        {
            // A lost response or a conflict can still have created a refund.
        }

        observed = await provider.GetAsync(resource, cancellationToken);
        var result = RefundVerification.ReadConfirmed(prepared, request, observed);
        return result is null ? null : await ledger.ConfirmRefundAsync(chargeId, request.OperationId, resource,
            result.RefundId, result.Amount, cancellationToken);
    }
}
