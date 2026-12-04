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

        var completed = message switch
        {
            PaymentSqsMessage.GenerateQuote generate => await IssueAsync(generate, cancellationToken),
            PaymentSqsMessage.ReservationCompleted reservation => await StartChargeAsync(reservation, cancellationToken),
            _ => false
        };
        if (completed)
            await inbox.RecordAsync(envelope.MessageId, envelope.OrderId, cancellationToken);
        else
            logger.LogInformation("Processamento pendente para a OS {OrderId} e a mensagem {MessageId}.",
                envelope.OrderId, envelope.MessageId);
        return completed;
    }

    private async Task<bool> IssueAsync(PaymentSqsMessage.GenerateQuote message, CancellationToken cancellationToken)
    {
        var request = message.Request;
        var issue = await quotes.RegisterIssueRequestAsync(request, cancellationToken);
        if (issue != QuoteIssueStatus.Pending)
            return issue is QuoteIssueStatus.Issued or QuoteIssueStatus.Closed;

        var latest = await quotes.FindLatestAsync(request.OrderId, cancellationToken);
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
            return await quotes.RegisterIssueRequestAsync(request, cancellationToken)
                is QuoteIssueStatus.Issued or QuoteIssueStatus.Closed;
        }
    }

    private async Task<bool> StartChargeAsync(PaymentSqsMessage.ReservationCompleted message, CancellationToken cancellationToken)
    {
        var request = message.Request;
        var latest = await quotes.FindLatestAsync(request.OrderId, cancellationToken);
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
