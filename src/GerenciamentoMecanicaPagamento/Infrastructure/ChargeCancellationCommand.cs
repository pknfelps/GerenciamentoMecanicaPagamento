using Amazon.Runtime;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;

namespace GerenciamentoMecanicaPagamento.Infrastructure;

internal static class ChargeCancellationCommand
{
    internal static async Task<int> RunAsync(string[] args, IServiceProvider services)
    {
        if (args is not ["--cancel-charge", var rawId] || !Guid.TryParseExact(rawId, "D", out var chargeId) || chargeId == Guid.Empty)
        {
            Console.Error.WriteLine("Informe o charge_id no formato UUID após --cancel-charge.");
            return 2;
        }

        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var provider = services.GetService<IPaymentProvider>();
            if (provider is null)
            {
                Console.Error.WriteLine("Configure o provedor de pagamentos para executar o cancelamento.");
                return 1;
            }

            var charge = await CancelAsync(chargeId, services.GetRequiredService<IPaymentLedger>(),
                services.GetRequiredService<IOrderPaymentState>(), provider, budget.Token);
            if (charge is null)
            {
                Console.Error.WriteLine("A cobrança não atende às condições da operação ou o provedor não confirmou sua indisponibilidade.");
                return 1;
            }

            Console.WriteLine($"Cobrança {charge.ChargeId:D} confirmada em {charge.Status}.");
            return 0;
        }
        catch (Exception error) when (error is AmazonServiceException or AmazonClientException or HttpRequestException
            or InvalidOperationException or OperationCanceledException)
        {
            Console.Error.WriteLine($"Não foi possível confirmar o cancelamento de {chargeId:D}. Tipo {error.GetType().Name}.");
            return 1;
        }
    }

    internal static async Task<Charge?> CancelAsync(Guid chargeId, IPaymentLedger ledger, IOrderPaymentState orders,
        IPaymentProvider provider, CancellationToken cancellationToken)
    {
        var charge = await ledger.FindChargeAsync(chargeId, cancellationToken);
        if (charge is null || !OperationalCharge.CanCheckUnavailable(charge) ||
            (await ledger.FindCurrentChargeAsync(charge.OrderId, cancellationToken))?.ChargeId != chargeId ||
            !await OperationalCharge.AwaitsPaymentAsync(charge, orders, cancellationToken))
            return null;

        var resourceId = charge.Provider.ResourceId!;
        var observed = await provider.GetAsync(resourceId, cancellationToken);
        var outcome = OperationalCharge.ReadUnavailable(charge, observed);
        if (outcome is null && charge.Status == ChargeStatus.Pending && observed.Status == "created" &&
            OperationalCharge.IsLinkedAndUnpaid(charge, observed))
        {
            outcome = await TryCancelWithProviderAsync(charge, resourceId, provider, cancellationToken);
        }

        return outcome is null ? null : await ledger.RecordChargeOutcomeAsync(chargeId, outcome, cancellationToken);
    }

    private static async Task<ChargeProviderOutcome?> TryCancelWithProviderAsync(Charge charge, string resourceId,
        IPaymentProvider provider, CancellationToken cancellationToken)
    {
        try
        {
            var response = await provider.CancelAsync(resourceId, $"cancel-{charge.ChargeId:D}", cancellationToken);
            if (OperationalCharge.ReadUnavailable(charge, response) is { } outcome)
                return outcome;
        }
        catch (HttpRequestException)
        {
            // A lost response or conflict can occur after a cancellation has already taken effect.
        }

        var observed = await provider.GetAsync(resourceId, cancellationToken);
        return OperationalCharge.ReadUnavailable(charge, observed);
    }
}
