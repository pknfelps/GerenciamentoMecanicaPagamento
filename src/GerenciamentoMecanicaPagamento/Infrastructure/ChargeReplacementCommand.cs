using Amazon.Runtime;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;

namespace GerenciamentoMecanicaPagamento.Infrastructure;

internal static class ChargeReplacementCommand
{
    internal static async Task<int> RunAsync(string[] args, IServiceProvider services)
    {
        if (args is not ["--replace-charge", var rawId] || !Guid.TryParseExact(rawId, "D", out var chargeId) || chargeId == Guid.Empty)
        {
            Console.Error.WriteLine("Informe o charge_id no formato UUID após --replace-charge.");
            return 2;
        }

        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var provider = services.GetService<IPaymentProvider>();
            if (provider is null)
            {
                Console.Error.WriteLine("Configure o provedor de pagamentos para executar a substituição.");
                return 1;
            }

            var replacement = await ReplaceFailedAsync(chargeId, services.GetRequiredService<IPaymentLedger>(),
                services.GetRequiredService<IOrderPaymentState>(), provider, services.GetRequiredService<TimeProvider>(), budget.Token);
            if (replacement is null)
            {
                Console.Error.WriteLine("A OS ou a cobrança não atende às condições de substituição.");
                return 1;
            }

            Console.WriteLine($"Cobrança substituta {replacement.ChargeId:D} da cobrança {chargeId:D} em {replacement.Status}.");
            return replacement.Status is ChargeStatus.Pending or ChargeStatus.Paid ? 0 : 1;
        }
        catch (Exception error) when (error is AmazonServiceException or AmazonClientException or HttpRequestException
            or InvalidOperationException or OperationCanceledException)
        {
            Console.Error.WriteLine($"Não foi possível concluir a substituição de {chargeId:D}. Tipo {error.GetType().Name}.");
            return 1;
        }
    }

    internal static async Task<Charge?> ReplaceFailedAsync(Guid chargeId, IPaymentLedger ledger, IOrderPaymentState orders,
        IPaymentProvider provider, TimeProvider clock, CancellationToken cancellationToken)
    {
        var previous = await ledger.FindChargeAsync(chargeId, cancellationToken);
        if (previous is not { Status: ChargeStatus.CreationFailed } ||
            previous.Provider.ResourceId is not null || previous.ConfirmedPaymentId is not null)
            return null;

        var current = await ledger.FindCurrentChargeAsync(previous.OrderId, cancellationToken);
        if (current is null || (current.ChargeId != chargeId && current.ReplacesChargeId != chargeId))
            return null;

        var state = await orders.ReadPaymentStateAsync(previous.OrderId, cancellationToken);
        if (state is not { Status: "WaitingForPayment" } || state.ApprovedQuoteVersion != previous.QuoteVersion)
            return null;

        if (current.ChargeId == chargeId)
        {
            current = await ledger.ReplaceChargeAsync(new(previous.OrderId, chargeId, Guid.NewGuid(), true), cancellationToken)
                ?? await ledger.FindCurrentChargeAsync(previous.OrderId, cancellationToken);
        }

        if (current?.ReplacesChargeId != chargeId)
            return null;

        await ChargeCreation.TryCompleteAsync(current, provider, ledger, clock, cancellationToken);
        return await ledger.FindChargeAsync(current.ChargeId, cancellationToken);
    }
}
