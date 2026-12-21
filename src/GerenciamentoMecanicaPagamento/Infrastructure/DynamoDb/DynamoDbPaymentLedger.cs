using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using static GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb.DynamoDbAttributes;
using static GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb.FinancialDocuments;
using DbItem = System.Collections.Generic.Dictionary<string, Amazon.DynamoDBv2.Model.AttributeValue>;

namespace GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

internal sealed record PaymentTables(string Charges, string OrderChargeState, string Payments, string Events, string ChargesByOrder);

internal sealed partial class DynamoDbPaymentLedger(IAmazonDynamoDB client, IQuoteStore quotes, TimeProvider clock,
    PaymentTables tables, ILogger<DynamoDbPaymentLedger>? logger = null) : IPaymentLedger, IPaymentNotificationLedger
{
    private const int MaxAttempts = 4;
    private const string ProviderName = "mercado-pago";

    public async Task<Charge?> FindChargeAsync(Guid chargeId, CancellationToken cancellationToken = default) =>
        (await LoadChargeAsync(chargeId, cancellationToken))?.Value;

    public async Task<Charge?> FindCurrentChargeAsync(Guid orderId, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var state = await LoadStateAsync(orderId, cancellationToken);
            if (state is null)
                return null;

            var charge = await RequiredChargeAsync(state.CurrentChargeId, cancellationToken);
            if (state == await LoadStateAsync(orderId, cancellationToken))
                return charge;
        }

        throw ConcurrentChange();
    }

    public async Task<IReadOnlyList<Charge>> ListChargesAsync(Guid orderId, CancellationToken cancellationToken = default)
    {
        var history = await QueryPartitionAsync(new QueryRequest
        {
            TableName = tables.Charges,
            IndexName = tables.ChargesByOrder,
            KeyConditionExpression = "order_id = :order",
            ExpressionAttributeValues = new() { [":order"] = Id(orderId) },
            ScanIndexForward = false
        }, cancellationToken);
        return history.Select(item => ReadCharge(item).Value).ToArray();
    }

    public async Task<Payment?> FindPaymentAsync(Guid chargeId, string providerPaymentId,
        CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(providerPaymentId) ? null :
            (await LoadPaymentAsync(chargeId, providerPaymentId, cancellationToken))?.Value;

    public async Task<IReadOnlyList<Payment>> ListPaymentsAsync(Guid chargeId, CancellationToken cancellationToken = default)
    {
        var attempts = await QueryPartitionAsync(new QueryRequest
        {
            TableName = tables.Payments,
            KeyConditionExpression = "charge_id = :charge",
            ExpressionAttributeValues = new() { [":charge"] = Id(chargeId) },
            ConsistentRead = true
        }, cancellationToken);
        return attempts.Select(item => ReadPayment(item).Value).ToArray();
    }

    public async Task<Charge?> StartChargeAsync(StartChargeRequest request, CancellationToken cancellationToken = default)
    {
        var quote = await quotes.FindAsync(request.OrderId, request.QuoteVersion, cancellationToken);
        if (quote is not { Status: QuoteStatus.Approved } || quote.LockOperationId != request.LockOperationId)
            return null;

        var now = clock.GetUtcNow();
        var charge = new Charge(Guid.NewGuid(), quote.OrderId, quote.Version, quote.Total, quote.Currency,
            ChargeStatus.Creating, now, now, new(ProviderName));
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var state = await LoadStateAsync(request.OrderId, cancellationToken);
            if (state is not null)
            {
                var initial = await RequiredChargeAsync(state.InitialChargeId, cancellationToken);
                return initial.QuoteVersion == request.QuoteVersion ? initial : null;
            }

            var insertState = OrderKey(request.OrderId);
            insertState["initial_charge_id"] = Id(charge.ChargeId);
            insertState["current_charge_id"] = Id(charge.ChargeId);
            if (await CommitAsync([PutCharge(charge), PutVersion(tables.OrderChargeState, insertState, "order_id", null)], cancellationToken))
                return charge;
        }

        throw ConcurrentChange();
    }

    public async Task<PreparedChargeCreation?> PrepareChargeCreationAsync(Guid chargeId, string? externalPosId,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var stored = await LoadChargeAsync(chargeId, cancellationToken);
            if (stored is not { } current)
                return null;
            var charge = current.Value;
            if (charge.Status != ChargeStatus.Creating || charge.Provider.ResourceId is not null ||
                charge.Provider.CreationRequestedAt.HasValue)
                return new(charge, false);

            var now = clock.GetUtcNow();
            var prepared = charge with
            {
                Provider = charge.Provider with { ExternalPosId = externalPosId, CreationRequestedAt = now },
                UpdatedAt = now
            };
            if (await CommitAsync([PutCharge(prepared, current.Revision)], cancellationToken))
                return new(prepared, true);
        }

        throw ConcurrentChange();
    }

    public async Task<Charge?> ReplaceChargeAsync(ReplaceChargeRequest request, CancellationToken cancellationToken = default)
    {
        if (request.NewChargeId == Guid.Empty || request.NewChargeId == request.PreviousChargeId)
            return null;

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var existing = await FindChargeAsync(request.NewChargeId, cancellationToken);
            if (existing is not null)
                return existing.OrderId == request.OrderId && existing.ReplacesChargeId == request.PreviousChargeId ? existing : null;

            var state = await LoadStateAsync(request.OrderId, cancellationToken);
            if (!request.OrderAwaitingPayment || state?.CurrentChargeId != request.PreviousChargeId)
                return null;

            var previous = await LoadChargeAsync(request.PreviousChargeId, cancellationToken);
            if (previous is not { } old || old.Value.OrderId != request.OrderId || old.Value.ConfirmedPaymentId is not null ||
                old.Value.Status is not (ChargeStatus.CreationFailed or ChargeStatus.Expired or ChargeStatus.Cancelled))
                return null;

            var now = clock.GetUtcNow();
            var replacement = new Charge(request.NewChargeId, old.Value.OrderId, old.Value.QuoteVersion, old.Value.Amount,
                old.Value.Currency, ChargeStatus.Creating, now, now, new(old.Value.Provider.Name), ReplacesChargeId: old.Value.ChargeId);
            var advance = new TransactWriteItem
            {
                Update = new()
                {
                    TableName = tables.OrderChargeState,
                    Key = OrderKey(request.OrderId),
                    ConditionExpression = "current_charge_id = :previous",
                    UpdateExpression = "SET current_charge_id = :next",
                    ExpressionAttributeValues = new()
                    {
                        [":previous"] = Id(request.PreviousChargeId),
                        [":next"] = Id(replacement.ChargeId)
                    }
                }
            };
            if (await CommitAsync([CheckCharge(old), PutCharge(replacement), advance], cancellationToken))
                return replacement;
        }

        throw ConcurrentChange();
    }

    public async Task<Charge?> RecordChargeOutcomeAsync(Guid chargeId, ChargeProviderOutcome outcome,
        CancellationToken cancellationToken = default)
    {
        if (outcome.PaymentAttempt is { } observed && !IsNonCreditAttempt(observed.Transaction, observed.Status))
            return null;

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var stored = await LoadChargeAsync(chargeId, cancellationToken);
            if (stored is not { } charge || !CanApply(charge.Value, outcome))
                return null;

            if (outcome.RequireCurrentCharge &&
                (await LoadStateAsync(charge.Value.OrderId, cancellationToken))?.CurrentChargeId != chargeId)
                return null;

            var update = ApplyChargeOutcome(charge.Value, outcome);
            var unchanged = ReferenceEquals(update, charge.Value);
            var writes = new List<TransactWriteItem>
            {
                unchanged ? CheckCharge(charge) : PutCharge(update, charge.Revision)
            };
            if (outcome.RequireCurrentCharge)
                writes.Add(CheckCurrent(charge.Value.OrderId, chargeId));
            if (outcome.PaymentAttempt is { } payment)
                await AddAttemptWriteAsync(writes, update, payment, cancellationToken);

            if (unchanged && writes.Count == 1 || await CommitAsync(writes, cancellationToken))
                return update;
        }

        throw ConcurrentChange();
    }

    private Charge ApplyChargeOutcome(Charge charge, ChargeProviderOutcome outcome)
    {
        if (charge.Status == outcome.Status &&
            (outcome.Status != ChargeStatus.Creating || charge.Provider.ResourceId is not null))
            return charge;

        return charge with
        {
            Status = outcome.Status,
            UpdatedAt = clock.GetUtcNow(),
            Provider = charge.Provider with { ResourceId = outcome.ResourceId ?? charge.Provider.ResourceId },
            QrData = outcome.QrData ?? charge.QrData,
            ExpiresAt = outcome.ExpiresAt ?? charge.ExpiresAt,
            CreationFailureCode = outcome.FailureCode
        };
    }

    private static bool CanApply(Charge current, ChargeProviderOutcome outcome)
    {
        if (outcome.ResourceId is { } incoming &&
            (string.IsNullOrWhiteSpace(incoming) || current.Provider.ResourceId is { } resource && resource != incoming))
            return false;

        var hasResource = !string.IsNullOrWhiteSpace(outcome.ResourceId ?? current.Provider.ResourceId);
        return outcome.Status switch
        {
            ChargeStatus.Creating => current.Status == ChargeStatus.Creating && hasResource,
            ChargeStatus.CreationFailed => (current.Status is ChargeStatus.Creating or ChargeStatus.CreationFailed) &&
                !hasResource && !string.IsNullOrWhiteSpace(outcome.FailureCode),
            ChargeStatus.Pending => (current.Status is ChargeStatus.Creating or ChargeStatus.Pending) && hasResource &&
                !string.IsNullOrWhiteSpace(outcome.QrData ?? current.QrData),
            ChargeStatus.Expired or ChargeStatus.Cancelled => hasResource &&
                (current.Status is ChargeStatus.Creating or ChargeStatus.Pending || current.Status == outcome.Status),
            _ => false
        };
    }

    private async Task<Charge> RequiredChargeAsync(Guid id, CancellationToken cancellationToken) =>
        await FindChargeAsync(id, cancellationToken) ??
        throw new InvalidOperationException("A cobrança referenciada pela OS não foi encontrada.");

    private async Task<OrderChargeState?> LoadStateAsync(Guid id, CancellationToken cancellationToken)
    {
        var item = await FindItemAsync(tables.OrderChargeState, OrderKey(id), cancellationToken);
        return item is null ? null : new(ReadId(item["initial_charge_id"]), ReadId(item["current_charge_id"]));
    }

    private async Task<Versioned<Charge>?> LoadChargeAsync(Guid id, CancellationToken cancellationToken)
    {
        var item = await FindItemAsync(tables.Charges, ChargeKey(id), cancellationToken);
        return item is null ? null : ReadCharge(item);
    }

    private async Task<Versioned<Payment>?> LoadPaymentAsync(Guid id, string paymentId, CancellationToken cancellationToken)
    {
        var item = await FindItemAsync(tables.Payments, PaymentKey(id, paymentId), cancellationToken);
        return item is null ? null : ReadPayment(item);
    }

    private async Task<DbItem?> FindItemAsync(string table, DbItem key, CancellationToken cancellationToken)
    {
        var response = await client.GetItemAsync(new GetItemRequest
        {
            TableName = table,
            Key = key,
            ConsistentRead = true
        }, cancellationToken);
        return response.Item is { Count: > 0 } ? response.Item : null;
    }

    private async Task<List<DbItem>> QueryPartitionAsync(QueryRequest request, CancellationToken cancellationToken)
    {
        var items = new List<DbItem>();
        do
        {
            var page = await client.QueryAsync(request, cancellationToken);
            if (page.Items is not null)
                items.AddRange(page.Items);
            request.ExclusiveStartKey = page.LastEvaluatedKey;
        } while (request.ExclusiveStartKey is { Count: > 0 });
        return items;
    }

    private TransactWriteItem PutCharge(Charge charge, int? revision = null) =>
        PutVersion(tables.Charges, WriteCharge(charge, (revision ?? 0) + 1), "charge_id", revision);

    private TransactWriteItem PutPayment(Payment payment, int? revision = null) =>
        PutVersion(tables.Payments, WritePayment(payment, (revision ?? 0) + 1), "charge_id", revision);

    private static TransactWriteItem PutVersion(string table, DbItem item, string partitionKey, int? expectedRevision) =>
        new()
        {
            Put = new()
            {
                TableName = table,
                Item = item,
                ConditionExpression = expectedRevision.HasValue ? "revision = :revision" : $"attribute_not_exists({partitionKey})",
                ExpressionAttributeValues = expectedRevision is { } revision ? new() { [":revision"] = Number(revision) } : null
            }
        };

    private TransactWriteItem CheckCharge(Versioned<Charge> charge) =>
        Check(tables.Charges, ChargeKey(charge.Value.ChargeId), "revision = :revision",
            new() { [":revision"] = Number(charge.Revision) });

    private TransactWriteItem CheckCurrent(Guid orderId, Guid chargeId) =>
        Check(tables.OrderChargeState, OrderKey(orderId), "current_charge_id = :current", new() { [":current"] = Id(chargeId) });

    private static TransactWriteItem Check(string table, DbItem key, string condition, DbItem values) => new()
    {
        ConditionCheck = new() { TableName = table, Key = key, ConditionExpression = condition, ExpressionAttributeValues = values }
    };

    private Task<bool> CommitAsync(List<TransactWriteItem> writes, CancellationToken cancellationToken,
        bool includesOutbox = false) =>
        DynamoDbTransactions.TryWriteAsync(client, writes, includesOutbox ? writes.Count - 1 : writes.Count, cancellationToken);

    private static InvalidOperationException ConcurrentChange() =>
        new("Os registros de pagamento foram alterados em paralelo. Repita a operação.");
}
