using GerenciamentoMecanica.Observability;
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
        InboxTelemetry.Identify(message.Envelope.MessageId, message.Envelope.OrderId);
        try
        {
            return await ProcessAsync(message, cancellationToken);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            Log(message, "failed", errorType: error.GetType().Name);
            throw;
        }
    }

    private async Task<bool> ProcessAsync(PaymentSqsMessage message, CancellationToken cancellationToken)
    {
        var envelope = message.Envelope;
        if (await inbox.ContainsAsync(envelope.MessageId, cancellationToken))
        {
            Log(message, "duplicate");
            return true;
        }

        var completed = message switch
        {
            PaymentSqsMessage.GenerateQuote generate => await IssueAsync(generate, cancellationToken),
            PaymentSqsMessage.ReservationCompleted reservation => await StartChargeAsync(reservation, cancellationToken),
            _ => false
        };
        if (completed)
            await inbox.RecordAsync(envelope.MessageId, envelope.OrderId, cancellationToken);
        else
            Log(message, "retry");
        return completed;
    }

    private async Task<bool> IssueAsync(PaymentSqsMessage.GenerateQuote message, CancellationToken cancellationToken)
    {
        var request = message.Request;
        var issue = await quotes.RegisterIssueRequestAsync(request, cancellationToken);
        if (issue != QuoteIssueStatus.Pending)
        {
            if (issue == QuoteIssueStatus.Closed)
                Log(message, "issuance_closed");
            if (issue == QuoteIssueStatus.Issued)
                Log(message, "already_issued");
            return issue is QuoteIssueStatus.Issued or QuoteIssueStatus.Closed;
        }

        var latest = await quotes.FindLatestAsync(request.OrderId, cancellationToken);
        if (latest is not null)
        {
            if (latest.Version >= request.QuoteVersion ||
                latest.Status is QuoteStatus.Approved or QuoteStatus.Rejected)
            {
                Log(message, "obsolete");
                return true;
            }
            if (latest.Status != QuoteStatus.ChangesRequested)
                return false;
        }

        var reservations = services.GetService<IReservationReader>();
        if (reservations is null)
        {
            Log(message, "reservation_reader_unavailable");
            return false;
        }

        try
        {
            await QuoteService.IssueCoreAsync(quotes, reservations, clock, request, message.Envelope.MessageId,
                cancellationToken);
            Log(message, "quote_issued");
            return true;
        }
        catch (QuoteFailure failure) when (failure.Kind is QuoteFailureKind.Conflict or QuoteFailureKind.InvalidReservation)
        {
            var result = await quotes.RegisterIssueRequestAsync(request, cancellationToken);
            if (result == QuoteIssueStatus.Closed)
                Log(message, "issuance_closed");
            if (result == QuoteIssueStatus.Issued)
                Log(message, "already_issued");
            return result is QuoteIssueStatus.Issued or QuoteIssueStatus.Closed;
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
        {
            Log(message, "charge_already_recorded", charge.ChargeId);
            return true;
        }

        var provider = services.GetService<IPaymentProvider>();
        if (provider is null)
        {
            Log(message, "provider_unavailable", charge.ChargeId);
            return false;
        }

        var completed = await ChargeCreation.TryCompleteAsync(charge, provider, charges, clock, cancellationToken);
        Log(message, completed ? "charge_creation_recorded" : "charge_creation_retry", charge.ChargeId);
        return completed;
    }

    private void Log(PaymentSqsMessage message, string outcome, Guid? chargeId = null, string? errorType = null)
    {
        var (version, operationId) = message switch
        {
            PaymentSqsMessage.GenerateQuote generate => (generate.Request.QuoteVersion, generate.Request.OperationId),
            PaymentSqsMessage.ReservationCompleted reservation => (reservation.Request.QuoteVersion, reservation.Request.LockOperationId),
            _ => throw new ArgumentOutOfRangeException(nameof(message))
        };
        logger.Log(errorType is null ? LogLevel.Information : LogLevel.Warning,
            "Consumo em Pagamento {outcome}. OS {order_id}, evento {message_type}, mensagem {message_id}, versão {quote_version}, operação {operation_id}, cobrança {charge_id}, erro {error_type}.",
            outcome, message.Envelope.OrderId, message.Envelope.MessageType, message.Envelope.MessageId,
            version, operationId, chargeId, errorType);
    }
}
