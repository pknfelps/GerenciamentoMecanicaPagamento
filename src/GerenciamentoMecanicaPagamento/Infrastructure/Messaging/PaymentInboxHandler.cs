using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

namespace GerenciamentoMecanicaPagamento.Infrastructure.Messaging;

internal sealed class PaymentInboxHandler(DynamoDbInbox inbox, IQuoteStore quotes, IPaymentLedger charges,
    IServiceProvider services, TimeProvider clock, ILogger<PaymentInboxHandler> logger) : IInboxHandler
{
    public async Task<bool> HandleAsync(string body, CancellationToken cancellationToken)
    {
        var message = PaymentSqsMessage.Read(body);
        var envelope = message.Envelope;
        if (await inbox.ContainsAsync(envelope.MessageId, cancellationToken))
            return true;

        var latest = await quotes.FindLatestAsync(envelope.OrderId, cancellationToken);
        var completed = message switch
        {
            PaymentSqsMessage.GenerateQuote generate => await IssueAsync(generate, latest, cancellationToken),
            PaymentSqsMessage.ReservationCompleted reservation => await StartChargeAsync(reservation, latest, cancellationToken),
            _ => false
        };
        if (completed)
            await inbox.RecordAsync(envelope.MessageId, envelope.OrderId, cancellationToken);
        else
            logger.LogInformation("Processamento pendente para a OS {OrderId} e a mensagem {MessageId}.",
                envelope.OrderId, envelope.MessageId);
        return completed;
    }

    private async Task<bool> IssueAsync(PaymentSqsMessage.GenerateQuote message, Quote? latest, CancellationToken cancellationToken)
    {
        var request = message.Request;
        if (latest is not null)
        {
            if (latest.Version >= request.QuoteVersion ||
                latest.Status is QuoteStatus.Approved or QuoteStatus.Rejected)
                return true;
            if (latest.Status != QuoteStatus.ChangesRequested)
                return false;
        }

        var reservations = services.GetService<IReservationReader>();
        if (reservations is null)
        {
            logger.LogWarning("Leitura da reserva indisponível para a mensagem {MessageId}.", message.Envelope.MessageId);
            return false;
        }

        try
        {
            await QuoteService.IssueCoreAsync(quotes, reservations, clock, request, message.Envelope.MessageId,
                cancellationToken);
            return true;
        }
        catch (QuoteFailure failure) when (failure.Kind is QuoteFailureKind.Conflict or QuoteFailureKind.InvalidReservation)
        {
            // The reservation lock or the previous decision may still be in flight.
            return false;
        }
    }

    private async Task<bool> StartChargeAsync(PaymentSqsMessage.ReservationCompleted message, Quote? latest,
        CancellationToken cancellationToken)
    {
        var request = message.Request;
        if (latest is null || latest.Version < request.QuoteVersion)
            return false;
        if (latest.Version > request.QuoteVersion || latest.LockOperationId != request.LockOperationId ||
            latest.Status is QuoteStatus.Rejected or QuoteStatus.ChangesRequested)
            return true;
        if (latest.Status != QuoteStatus.Approved)
            return false;

        var charge = await charges.StartChargeAsync(request, cancellationToken);
        if (charge is null)
            return false;
        if (charge.Status != ChargeStatus.Creating)
            return true;

        var provider = services.GetService<IPaymentProvider>();
        if (provider is null)
        {
            logger.LogWarning("Provedor de pagamento indisponível para a mensagem {MessageId}.", message.Envelope.MessageId);
            return false;
        }

        return await ChargeCreation.TryCompleteAsync(charge, provider, charges, clock, cancellationToken);
    }
}
