using Amazon.DynamoDBv2.Model;
using GerenciamentoMecanica.Observability;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;

namespace GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

internal sealed partial class DynamoDbPaymentLedger
{
    public async Task<bool> ApplyOutcomeAsync(NotificationLease lease, ChargeNotificationOutcome outcome,
        CancellationToken cancellationToken = default)
    {
        var chargeOutcome = outcome.ChargeOutcome;
        var paymentAttempt = outcome.PaymentAttempt;
        if (string.IsNullOrWhiteSpace(outcome.ProviderResourceId) ||
            (chargeOutcome is not null &&
                (chargeOutcome.Status is not (ChargeStatus.Pending or ChargeStatus.Expired or ChargeStatus.Cancelled) ||
                 chargeOutcome.ResourceId is { } resource && resource != outcome.ProviderResourceId)) ||
            (paymentAttempt is not null && !IsNonCreditAttempt(paymentAttempt.Transaction, paymentAttempt.Status)))
            return false;

        for (var retry = 0; retry < MaxAttempts; retry++)
        {
            var stored = await LoadChargeAsync(outcome.ChargeId, cancellationToken);
            if (stored is not { } charge || charge.Value.Provider.ResourceId != outcome.ProviderResourceId)
                return false;

            var canApply = chargeOutcome is not null && CanApply(charge.Value, chargeOutcome);
            if (!canApply && chargeOutcome?.Status == ChargeStatus.Pending &&
                charge.Value.Status is (ChargeStatus.Creating or ChargeStatus.Pending))
                return false;

            var update = canApply
                ? ApplyChargeOutcome(charge.Value, chargeOutcome!)
                : charge.Value;
            var writes = new List<TransactWriteItem>
            {
                ReferenceEquals(update, charge.Value) ? CheckCharge(charge) : PutCharge(update, charge.Revision)
            };

            if (paymentAttempt is { } attempt)
                await AddAttemptWriteAsync(writes, update, attempt, cancellationToken);

            switch (await CommitObservationAsync(writes, lease, update, cancellationToken))
            {
                case ObservationWrite.Committed:
                    return true;
                case ObservationWrite.LeaseLost:
                    return false;
            }
        }

        throw ConcurrentChange();
    }

    private enum ObservationWrite { Committed, Retry, LeaseLost }

    private async Task<ObservationWrite> CommitObservationAsync(List<TransactWriteItem> writes, NotificationLease? lease,
        Charge charge, CancellationToken cancellationToken, string? errorCode = null, TransactWriteItem? outbox = null)
    {
        if (lease is not null)
        {
            writes.Add(new()
            {
                Update = IntegrationEventDocument.Finish(tables.Events, lease, clock.GetUtcNow(), charge.ChargeId, errorCode,
                    provider: charge.Provider)
            });
        }
        if (outbox is not null)
            writes.Add(outbox);

        if (await CommitAsync(writes, cancellationToken, includesOutbox: outbox is not null))
        {
            if (lease is not null)
                ObserveCommittedNotification(lease, charge, errorCode);
            return ObservationWrite.Committed;
        }
        if (lease is null)
            return ObservationWrite.Retry;

        return await CheckObservationLeaseAsync(lease, charge, cancellationToken);
    }

    private void ObserveCommittedNotification(NotificationLease lease, Charge charge, string? errorCode)
    {
        var outcome = lease.AttemptCount > 1 ? "recovered" : "succeeded";
        if (errorCode is not null) outcome = "failed";

        OperationSignals.Record("webhook.process", outcome, errorCode is null ? "PROCESSED" : "FAILED", lease.AttemptCount,
            new(OrderId: charge.OrderId, QuoteVersion: charge.QuoteVersion, ChargeId: charge.ChargeId, ProviderNotificationKey: lease.EventKey), logger);
    }

    private async Task<ObservationWrite> CheckObservationLeaseAsync(NotificationLease lease, Charge charge, CancellationToken cancellationToken)
    {
        var item = await FindItemAsync(tables.Events, IntegrationEventDocument.Key(lease.EventKey), cancellationToken);
        var notification = IntegrationEventDocument.Read(item);
        return IntegrationEventDocument.OwnsLease(notification, lease, clock.GetUtcNow()) &&
            notification!.Provider == charge.Provider.Name && notification.ResourceId == charge.Provider.ResourceId &&
            (notification.ChargeId is null || notification.ChargeId == charge.ChargeId)
            ? ObservationWrite.Retry : ObservationWrite.LeaseLost;
    }
}
