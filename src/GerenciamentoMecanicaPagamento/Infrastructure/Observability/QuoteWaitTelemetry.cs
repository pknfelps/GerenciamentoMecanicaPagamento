using System.Diagnostics;
using System.Diagnostics.Metrics;
using GerenciamentoMecanicaPagamento.Domain;

namespace GerenciamentoMecanicaPagamento.Infrastructure.Observability;

internal sealed record QuoteWaitSnapshot(long Count, DateTimeOffset? OldestIssuedAt, DateTimeOffset ObservedAt);

internal sealed class QuoteWaitTelemetry
{
    internal const string MeterName = "Mecanica.Quotes";
    internal static readonly TimeSpan SnapshotLifetime = TimeSpan.FromSeconds(90);
    private static readonly ActivitySource Source = new(MeterName);
    private readonly TimeProvider clock;
    private readonly ILogger<QuoteWaitTelemetry> logger;
    private readonly Histogram<double> decided;
    private readonly Counter<long> failures;
    private readonly ObservableGauge<long> waitingCount;
    private readonly ObservableGauge<double> oldestAge;
    private readonly ObservableGauge<double> snapshotAge;
    private QuoteWaitSnapshot? snapshot;

    public QuoteWaitTelemetry(IMeterFactory factory, TimeProvider clock, ILogger<QuoteWaitTelemetry> logger)
    {
        this.clock = clock;
        this.logger = logger;
        var meter = factory.Create(MeterName);
        decided = meter.CreateHistogram<double>("mecanica.quotes.decision.wait.duration", "s");
        failures = meter.CreateCounter<long>("mecanica.quotes.telemetry.failures", "{failure}");
        waitingCount = meter.CreateObservableGauge("mecanica.quotes.awaiting.count", ObserveCount, "{quote}");
        oldestAge = meter.CreateObservableGauge("mecanica.quotes.awaiting.oldest.age", ObserveOldestAge, "s");
        snapshotAge = meter.CreateObservableGauge("mecanica.quotes.awaiting.snapshot.age", ObserveSnapshotAge, "s");
    }

    internal bool HasWaitingObservers => waitingCount.Enabled || oldestAge.Enabled || snapshotAge.Enabled;

    internal void Publish(QuoteWaitSnapshot value)
    {
        if (value.Count < 0 || value.ObservedAt == DateTimeOffset.MinValue || value.ObservedAt == DateTimeOffset.MaxValue ||
            (value.Count == 0 && value.OldestIssuedAt is not null) ||
            (value.Count > 0 && (value.OldestIssuedAt is not { } oldest || oldest == DateTimeOffset.MinValue || oldest > value.ObservedAt)))
            throw new InvalidOperationException("Snapshot de espera de orçamento inválido.");
        Volatile.Write(ref snapshot, value);
    }

    private (QuoteWaitSnapshot? Value, double Age) ReadSnapshot()
    {
        var value = Volatile.Read(ref snapshot);
        return value is null ? (null, -1) : (value, (clock.GetUtcNow() - value.ObservedAt).TotalSeconds);
    }

    private IEnumerable<Measurement<long>> ObserveCount()
    {
        var (value, age) = ReadSnapshot();
        return value is not null && age >= 0 && age <= SnapshotLifetime.TotalSeconds ? [new(value.Count)] : [];
    }

    private IEnumerable<Measurement<double>> ObserveOldestAge()
    {
        var (value, age) = ReadSnapshot();
        if (value is null || age < 0 || age > SnapshotLifetime.TotalSeconds) return [];
        // Zero means no waiting version; absence means no usable snapshot.
        var seconds = value.OldestIssuedAt is { } oldest ? (value.ObservedAt - oldest).TotalSeconds + age : 0;
        return [new(seconds)];
    }

    private IEnumerable<Measurement<double>> ObserveSnapshotAge()
    {
        var (value, age) = ReadSnapshot();
        return value is not null && age >= 0 ? [new(age)] : [];
    }

    internal void RecordDecision(Quote quote)
    {
        try
        {
            var decision = quote.Decision ?? throw new InvalidOperationException();
            var outcome = (quote.Status, decision.Type) switch
            {
                (QuoteStatus.Approved, QuoteDecisionType.Approve) => "approved",
                (QuoteStatus.Rejected, QuoteDecisionType.Reject) => "rejected",
                (QuoteStatus.ChangesRequested, QuoteDecisionType.RequestChanges) => "changes_requested",
                _ => throw new InvalidOperationException()
            };
            // The candidate was read from the version, then its decision committed atomically.
            var seconds = (decision.RecordedAt - quote.IssuedAt).TotalSeconds;
            if (quote.Version <= 0 || quote.OrderId == Guid.Empty || quote.IssuedAt == DateTimeOffset.MinValue ||
                decision.RecordedAt == DateTimeOffset.MaxValue || seconds < 0)
                throw new InvalidOperationException();
            using var activity = Source.StartActivity("quote decision", ActivityKind.Internal);
            activity?.SetTag("order_id", quote.OrderId.ToString());
            activity?.SetTag("quote_version", quote.Version);
            activity?.SetTag("operation_id", quote.LockOperationId.ToString());
            activity?.SetTag("outcome", outcome);
            activity?.SetTag("wait_seconds", seconds);
            activity?.SetStatus(ActivityStatusCode.Ok);
            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation(new EventId(2060, "QuoteDecisionCommitted"),
                    "Decisão confirmada na OS {OrderId}, orçamento {QuoteVersion}, operação {OperationId}, resultado {Outcome}, emitido em {IssuedAt}, decidido em {DecidedAt}, espera {WaitSeconds} segundos.",
                    quote.OrderId, quote.Version, quote.LockOperationId, outcome, quote.IssuedAt.UtcDateTime,
                    decision.RecordedAt.UtcDateTime, seconds);
            decided.Record(seconds, new KeyValuePair<string, object?>("outcome", outcome));
        }
        catch { RecordFailure("record_decision"); }
    }

    internal void RecordFailure(string operation)
    {
        try
        {
            if (operation is not ("record_decision" or "collect_waiting")) operation = "collect_waiting";
            failures.Add(1, new("operation", operation), new("outcome", "failure"));
            logger.LogWarning(new EventId(2061, "QuoteObservationFailed"),
                "Falha técnica na observação de orçamento, operação {Operation}.", operation);
        }
        catch { /* Never change a committed decision because observation failed. */ }
    }
}
