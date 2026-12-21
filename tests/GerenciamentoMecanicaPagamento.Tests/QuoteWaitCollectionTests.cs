using GerenciamentoMecanicaPagamento.Infrastructure.Observability;
using Microsoft.Extensions.DependencyInjection;

namespace GerenciamentoMecanicaPagamento.Tests;

[TestFixture, NonParallelizable]
public sealed class QuoteWaitCollectionTests
{
    private static double Value(QuoteWaitPoint[] points, string suffix) =>
        points.Single(point => point.Name == "mecanica.quotes.awaiting." + suffix).Value;

    [Test]
    public void GaugesAdvanceWithClockAndSuppressExpiredOrBackwardSnapshots()
    {
        var clock = new QuoteWaitClock();
        using var recording = new QuoteWaitRecording();
        using var services = QuoteWaitTestServices.Build(clock);
        var telemetry = services.GetRequiredService<QuoteWaitTelemetry>();
        Assert.That(recording.Observe(), Is.Empty);
        telemetry.Publish(new(1, clock.Now.AddSeconds(-60), clock.Now));
        clock.Advance(30);
        var fresh = recording.Observe();
        Assert.That(Value(fresh, "count"), Is.EqualTo(1));
        Assert.That(Value(fresh, "oldest.age"), Is.EqualTo(90));
        Assert.That(Value(fresh, "snapshot.age"), Is.EqualTo(30));
        clock.Advance(61);
        var stale = recording.Observe();
        Assert.That(stale.Select(point => point.Name), Is.EqualTo(new[] { "mecanica.quotes.awaiting.snapshot.age" }));
        Assert.That(Value(stale, "snapshot.age"), Is.EqualTo(91));
        clock.Advance(-92);
        Assert.That(recording.Observe(), Is.Empty, "Clock rollback cannot emit negative ages.");
        QuoteWaitEvidence.Write("snapshot-clock", new { fresh, stale, backward_clock_emits_nothing = true });
    }

    [Test]
    public async Task FailedCollectionDoesNotPublishAnArtificialEmptyValueAndRecoveryReplacesIt()
    {
        var clock = new QuoteWaitClock();
        using var recording = new QuoteWaitRecording();
        using var services = QuoteWaitTestServices.Build(clock);
        var telemetry = services.GetRequiredService<QuoteWaitTelemetry>();
        var reader = new Stub(clock) { Failing = true };
        using var worker = new QuoteWaitWorker(reader, telemetry, clock);
        await worker.RefreshAsync(default);
        Assert.That(recording.Observe(), Is.Empty);
        Assert.That(recording.Failures.Single().Tags["operation"], Is.EqualTo("collect_waiting"));
        reader.Failing = false;
        await worker.RefreshAsync(default);
        var recovered = recording.Observe();
        Assert.That(Value(recovered, "count"), Is.EqualTo(1));
        Assert.That(Value(recovered, "oldest.age"), Is.EqualTo(120));
        reader.Failing = true;
        clock.Advance(91);
        await worker.RefreshAsync(default);
        var stale = recording.Observe();
        Assert.That(stale.Select(point => point.Name), Is.EqualTo(new[] { "mecanica.quotes.awaiting.snapshot.age" }));
        reader.Failing = false;
        await worker.RefreshAsync(default);
        Assert.That(Value(recording.Observe(), "count"), Is.EqualTo(1));
        QuoteWaitEvidence.Write("collection-failure", new { recovered, stale, failures = recording.Failures.ToArray() });
    }

    [Test]
    public async Task ExpiredCollectionBudgetDiscardsTheAttemptWithoutAnEmptySnapshot()
    {
        var clock = new QuoteWaitClock();
        using var recording = new QuoteWaitRecording();
        using var services = QuoteWaitTestServices.Build(clock);
        using var worker = new QuoteWaitWorker(new SlowReader(), services.GetRequiredService<QuoteWaitTelemetry>(), clock);
        await worker.RefreshAsync(default);
        Assert.That(recording.Observe(), Is.Empty);
        Assert.That(recording.Failures.Single().Tags["operation"], Is.EqualTo("collect_waiting"));
    }

    private sealed class SlowReader : IQuoteWaitReader
    {
        public async Task<QuoteWaitSnapshot> ReadAsync(CancellationToken token)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("No result after cancellation.");
        }
    }

    [Test]
    public async Task NoWaitingObserverMeansNoDatabaseCollection()
    {
        var clock = new QuoteWaitClock();
        using var recording = new QuoteWaitRecording(gauges: false);
        using var services = QuoteWaitTestServices.Build(clock);
        var reader = new Stub(clock);
        using var worker = new QuoteWaitWorker(reader, services.GetRequiredService<QuoteWaitTelemetry>(), clock);
        await worker.RefreshAsync(default);
        Assert.That(reader.Calls, Is.Zero);
        Assert.That(recording.Failures, Is.Empty);
    }

    [Test]
    public async Task HostedWorkerCollectsAtStartupAndStopsWithoutCountingCancellationAsFailure()
    {
        var clock = new QuoteWaitClock();
        using var recording = new QuoteWaitRecording();
        using var services = QuoteWaitTestServices.Build(clock);
        var reader = new Stub(clock);
        using var worker = new QuoteWaitWorker(reader, services.GetRequiredService<QuoteWaitTelemetry>(), clock);
        await worker.StartAsync(default);
        var deadline = DateTime.UtcNow.AddSeconds(3);
        QuoteWaitPoint[] observed;
        do { await Task.Delay(10); observed = recording.Observe(); }
        while (observed.Length == 0 && DateTime.UtcNow < deadline);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await worker.StopAsync(stop.Token);
        Assert.That(Value(observed, "count"), Is.EqualTo(1));
        Assert.That(reader.Calls, Is.EqualTo(1));
        Assert.That(recording.Failures, Is.Empty);
    }

    [TestCase("negative-count")]
    [TestCase("future-issue")]
    [TestCase("inconsistent-empty")]
    public void InvalidSnapshotsDoNotReplaceTheLastGoodData(string invalid)
    {
        var clock = new QuoteWaitClock();
        using var recording = new QuoteWaitRecording();
        using var services = QuoteWaitTestServices.Build(clock);
        var telemetry = services.GetRequiredService<QuoteWaitTelemetry>();
        telemetry.Publish(new(1, clock.Now.AddSeconds(-10), clock.Now));
        var bad = invalid switch
        {
            "negative-count" => new QuoteWaitSnapshot(-1, null, clock.Now),
            "future-issue" => new(1, clock.Now.AddSeconds(1), clock.Now),
            _ => new(0, clock.Now, clock.Now)
        };
        Assert.Throws<InvalidOperationException>(() => telemetry.Publish(bad));
        Assert.That(Value(recording.Observe(), "count"), Is.EqualTo(1));
    }

    private sealed class Stub(QuoteWaitClock clock) : IQuoteWaitReader
    {
        internal int Calls { get; private set; }
        internal bool Failing { get; set; }
        public Task<QuoteWaitSnapshot> ReadAsync(CancellationToken token)
        {
            Calls++;
            token.ThrowIfCancellationRequested();
            return Failing ? throw new InvalidOperationException("synthetic-read-failure")
                : Task.FromResult(new QuoteWaitSnapshot(1, clock.Now.AddSeconds(-120), clock.Now));
        }
    }
}
