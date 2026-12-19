using Amazon.DynamoDBv2.Model;
using GerenciamentoMecanicaPagamento.Domain;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;
using GerenciamentoMecanicaPagamento.Infrastructure.Observability;
using Microsoft.Extensions.DependencyInjection;
using static GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb.DynamoDbAttributes;

namespace GerenciamentoMecanicaPagamento.Tests;

[TestFixture, NonParallelizable]
public sealed class QuoteWaitMetricsTests : DynamoDbLocalTests
{
    [SetUp]
    public async Task EmptyQuotes()
    {
        var page = await Client.ScanAsync(new ScanRequest { TableName = QuotesTable, ProjectionExpression = "order_id, #version",
            ExpressionAttributeNames = new() { ["#version"] = "version" } });
        foreach (var key in page.Items) await Client.DeleteItemAsync(QuotesTable, key);
    }

    private static Quote Candidate(QuoteWaitClock clock, Guid? orderId = null, int version = 1) =>
        new(orderId ?? Guid.NewGuid(), version, Guid.NewGuid(), clock.GetUtcNow(),
            [new(QuoteItemType.Material, Guid.NewGuid(), "PRIVATE_QUOTE_ITEM", 1, 10, 10)]);

    private static double Point(QuoteWaitPoint[] values, string suffix) => values.Single(row => row.Name == "mecanica.quotes.awaiting." + suffix).Value;

    [TestCase(QuoteDecisionType.Approve, "approved")]
    [TestCase(QuoteDecisionType.Reject, "rejected")]
    [TestCase(QuoteDecisionType.RequestChanges, "changes_requested")]
    public async Task OpenVersionAgesAndCommittedDecisionUsesItsPersistedTimes(QuoteDecisionType type, string outcome)
    {
        var clock = new QuoteWaitClock();
        using var recording = new QuoteWaitRecording();
        using var services = QuoteWaitTestServices.Build(clock);
        var telemetry = services.GetRequiredService<QuoteWaitTelemetry>();
        var store = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable, telemetry);
        var reader = new DynamoDbQuoteWaitReader(Client, QuotesTable, clock, pageSize: 1);
        var worker = new QuoteWaitWorker(reader, telemetry, clock);
        Assert.That(recording.Observe(), Is.Empty, "No fabricated empty snapshot at startup.");
        var quote = Candidate(clock);
        Assert.That(await store.TryIssueAsync(quote, null, default), Is.True);
        clock.Advance(60);
        await worker.RefreshAsync(default);
        var before = recording.Observe();
        Assert.That(Point(before, "count"), Is.EqualTo(1));
        Assert.That(Point(before, "oldest.age"), Is.EqualTo(60));
        var persisted = await store.FindAsync(quote.OrderId, quote.Version, default);
        var decision = persisted!.Decide(Guid.NewGuid(), type, type == QuoteDecisionType.RequestChanges ? "PRIVATE_COMMENT" : null, clock.Now);
        Assert.That(await store.TryDecideAsync(decision, default), Is.True);
        Assert.That(await store.TryDecideAsync(decision, default), Is.False);
        var raw = (await Client.GetItemAsync(QuotesTable, new() { ["order_id"] = Id(quote.OrderId), ["version"] = Number(quote.Version) }, true)).Item;
        Assert.That(raw.ContainsKey(DynamoDbQuoteWaitReader.PartitionAttribute), Is.False);
        Assert.That(recording.Durations.Single().Value, Is.EqualTo(60));
        Assert.That(recording.Durations.Single().Tags, Is.EquivalentTo(new Dictionary<string, object?> { ["outcome"] = outcome }));
        Assert.That(ReadTimestamp(raw["issued_at"]), Is.EqualTo(quote.IssuedAt));
        Assert.That(ReadTimestamp(raw["decision"].M["recorded_at"]), Is.EqualTo(decision.Decision!.RecordedAt));
        clock.Advance(300); // downstream/internal work cannot extend the already recorded client wait.
        await worker.RefreshAsync(default);
        var after = recording.Observe();
        Assert.That(Point(after, "count"), Is.Zero);
        Assert.That(Point(after, "oldest.age"), Is.Zero);
        Assert.That(recording.Durations.Single().Value, Is.EqualTo(60));
        Assert.That(recording.Failures, Is.Empty);
        QuoteWaitEvidence.Write("decision-" + outcome, new { order_id = quote.OrderId, quote_version = quote.Version,
            issued_at = quote.IssuedAt, decided_at = decision.Decision.RecordedAt, outcome, before, after,
            durations = recording.Durations.ToArray(), sparse_partition_removed = true });
    }

    [Test]
    public async Task PagedCollectionFindsOldestAndARevisedVersionStartsItsOwnWait()
    {
        var clock = new QuoteWaitClock();
        using var recording = new QuoteWaitRecording();
        using var services = QuoteWaitTestServices.Build(clock);
        var telemetry = services.GetRequiredService<QuoteWaitTelemetry>();
        var store = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable, telemetry);
        var reader = new DynamoDbQuoteWaitReader(Client, QuotesTable, clock, pageSize: 1);
        var worker = new QuoteWaitWorker(reader, telemetry, clock);
        var first = Candidate(clock);
        await store.TryIssueAsync(first, null, default);
        clock.Advance(30);
        var other = Candidate(clock);
        await store.TryIssueAsync(other, null, default);
        clock.Advance(30);
        await worker.RefreshAsync(default);
        var two = recording.Observe();
        Assert.That(Point(two, "count"), Is.EqualTo(2));
        Assert.That(Point(two, "oldest.age"), Is.EqualTo(60));
        await store.TryDecideAsync(first.Decide(Guid.NewGuid(), QuoteDecisionType.RequestChanges, "PRIVATE_COMMENT", clock.Now), default);
        clock.Advance(300);
        var revised = Candidate(clock, first.OrderId, version: 10);
        Assert.That(await store.TryIssueAsync(revised, first.Version, default), Is.True);
        clock.Advance(20);
        await worker.RefreshAsync(default);
        var reissued = recording.Observe();
        Assert.That(Point(reissued, "count"), Is.EqualTo(2));
        Assert.That(Point(reissued, "oldest.age"), Is.EqualTo(350));
        await store.TryDecideAsync(revised.Decide(Guid.NewGuid(), QuoteDecisionType.Approve, null, clock.Now), default);
        Assert.That(recording.Durations.Select(row => row.Value), Is.EqualTo(new[] { 60d, 20d }));
        Assert.That((await store.FindAsync(first.OrderId, 1, default))!.Decision!.RecordedAt, Is.EqualTo(first.IssuedAt.AddSeconds(60)));
        await worker.RefreshAsync(default);
        var one = recording.Observe();
        Assert.That(Point(one, "count"), Is.EqualTo(1));
        Assert.That(Point(one, "oldest.age"), Is.EqualTo(350));
        QuoteWaitEvidence.Write("paged-revision", new { order_id = first.OrderId, initial_version = 1, revised_version = 10,
            two, reissued, one, durations = recording.Durations.ToArray(), page_size = 1 });
    }

    [Test]
    public async Task AClosedBaseVersionIsDiscardedEvenWhenStillPresentInTheWaitIndex()
    {
        var clock = new QuoteWaitClock();
        var store = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
        var quote = Candidate(clock);
        await store.TryIssueAsync(quote, null, default);
        await store.TryDecideAsync(quote.Decide(Guid.NewGuid(), QuoteDecisionType.Reject, null, clock.Now), default);
        // Simulates a stale index candidate; the consistent base-table check must win.
        await Client.UpdateItemAsync(new UpdateItemRequest { TableName = QuotesTable,
            Key = new() { ["order_id"] = Id(quote.OrderId), ["version"] = Number(quote.Version) },
            UpdateExpression = "SET awaiting_partition = :awaiting", ExpressionAttributeValues = new() { [":awaiting"] = Text(DynamoDbQuoteWaitReader.Partition) } });
        var snapshot = await new DynamoDbQuoteWaitReader(Client, QuotesTable, clock).ReadAsync(default);
        Assert.That(snapshot.Count, Is.Zero);
        Assert.That(snapshot.OldestIssuedAt, Is.Null);
    }

    [Test]
    public async Task CompetingDecisionsAndARealZeroWaitProduceOnlyOneCommittedMeasurement()
    {
        var clock = new QuoteWaitClock();
        using var recording = new QuoteWaitRecording();
        using var services = QuoteWaitTestServices.Build(clock);
        var store = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable, services.GetRequiredService<QuoteWaitTelemetry>());
        var quote = Candidate(clock);
        await store.TryIssueAsync(quote, null, default);
        var outcomes = await Task.WhenAll(store.TryDecideAsync(quote.Decide(Guid.NewGuid(), QuoteDecisionType.Approve, null, clock.Now), default),
            store.TryDecideAsync(quote.Decide(Guid.NewGuid(), QuoteDecisionType.Reject, null, clock.Now), default));
        Assert.That(outcomes.Count(value => value), Is.EqualTo(1));
        Assert.That(recording.Durations.Count(), Is.EqualTo(1));
        Assert.That(recording.Durations.Single().Value, Is.Zero);
    }

    [Test]
    public async Task FailedOutboxCommitPreservesTheOpenVersionAndDoesNotEmitADecision()
    {
        var clock = new QuoteWaitClock();
        using var recording = new QuoteWaitRecording();
        using var services = QuoteWaitTestServices.Build(clock);
        var store = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable, services.GetRequiredService<QuoteWaitTelemetry>());
        var quote = Candidate(clock);
        await store.TryIssueAsync(quote, null, default);
        var key = IntegrationEventDocument.Key($"outbox#quote#{quote.OrderId:D}#{quote.Version}#decision");
        await Client.PutItemAsync(EventsTable, key);
        clock.Advance(15);
        var decision = quote.Decide(Guid.NewGuid(), QuoteDecisionType.Approve, null, clock.Now);
        Assert.ThrowsAsync<TransactionCanceledException>(() => store.TryDecideAsync(decision, default));
        Assert.That(recording.Durations, Is.Empty);
        var stillOpen = await new DynamoDbQuoteWaitReader(Client, QuotesTable, clock).ReadAsync(default);
        Assert.That(stillOpen.Count, Is.EqualTo(1));
        Assert.That(stillOpen.OldestIssuedAt, Is.EqualTo(quote.IssuedAt));
        await Client.DeleteItemAsync(EventsTable, key);
        Assert.That(await store.TryDecideAsync(decision, default), Is.True);
        Assert.That(recording.Durations.Single().Value, Is.EqualTo(15));
    }

    [Test]
    public async Task ABackwardDecisionClockDoesNotInventZeroOrChangeTheCommittedDecision()
    {
        var clock = new QuoteWaitClock();
        using var recording = new QuoteWaitRecording();
        using var services = QuoteWaitTestServices.Build(clock);
        var store = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable, services.GetRequiredService<QuoteWaitTelemetry>());
        var quote = Candidate(clock);
        await store.TryIssueAsync(quote, null, default);
        clock.Advance(-1);
        Assert.That(await store.TryDecideAsync(quote.Decide(Guid.NewGuid(), QuoteDecisionType.Approve, null, clock.Now), default), Is.True);
        Assert.That((await store.FindAsync(quote.OrderId, quote.Version, default))!.Status, Is.EqualTo(QuoteStatus.Approved));
        Assert.That(recording.Durations, Is.Empty);
        Assert.That(recording.Failures.Single().Tags["operation"], Is.EqualTo("record_decision"));
    }

    [Test]
    public async Task MeasurementFailureCannotUndoACommittedDecision()
    {
        var clock = new QuoteWaitClock();
        using var recording = new QuoteWaitRecording();
        using var services = QuoteWaitTestServices.Build(clock);
        var store = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable, services.GetRequiredService<QuoteWaitTelemetry>());
        var quote = Candidate(clock);
        await store.TryIssueAsync(quote, null, default);
        recording.AfterMeasurement = point => { if (point.Name.EndsWith("wait.duration")) throw new InvalidOperationException("synthetic-observer-failure"); };
        Assert.That(await store.TryDecideAsync(quote.Decide(Guid.NewGuid(), QuoteDecisionType.Approve, null, clock.Now), default), Is.True);
        Assert.That((await store.FindAsync(quote.OrderId, quote.Version, default))!.Status, Is.EqualTo(QuoteStatus.Approved));
        Assert.That(recording.Failures.Single().Tags["operation"], Is.EqualTo("record_decision"));
    }
}
