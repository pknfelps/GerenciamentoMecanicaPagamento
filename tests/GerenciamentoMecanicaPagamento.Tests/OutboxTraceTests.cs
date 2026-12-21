using System.Diagnostics;
using System.Text.Json;
using GerenciamentoMecanica.Observability;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace GerenciamentoMecanica.OutboxTesting;

[TestFixture, NonParallelizable]
public sealed class OutboxTraceTests
{
    [Test]
    public void CaptureStoresOnlyTheOriginalW3CContext()
    {
        using var original = new Activity("original-event").SetIdFormat(ActivityIdFormat.W3C).Start();
        original.TraceStateString = "private=DO_NOT_PROPAGATE";
        original.AddBaggage("secret", "DO_NOT_PROPAGATE");
        var stored = OutboxTelemetry.Capture();
        var parsed = OutboxTelemetry.Read(stored);
        Assert.That(stored, Is.EqualTo(original.Id));
        Assert.That(parsed.TraceId, Is.EqualTo(original.TraceId));
        Assert.That(parsed.SpanId, Is.EqualTo(original.SpanId));
        Assert.That(parsed.TraceState, Is.Null.Or.Empty);
        Assert.That(stored, Does.Not.Contain("DO_NOT_PROPAGATE"));
    }

    [Test]
    public void NoAmbientActivityStillCreatesAValidContext()
    {
        var previous = Activity.Current;
        try
        {
            Activity.Current = null;
            var context = OutboxTelemetry.Read(OutboxTelemetry.Capture());
            Assert.That(context.TraceId, Is.Not.EqualTo(default(ActivityTraceId)));
            Assert.That(context.SpanId, Is.Not.EqualTo(default(ActivitySpanId)));
            Assert.That(context.TraceFlags, Is.EqualTo(ActivityTraceFlags.Recorded));
        }
        finally { Activity.Current = previous; }
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("private-data")]
    [TestCase("00-00000000000000000000000000000000-2222222222222222-01")]
    [TestCase("00-11111111111111111111111111111111-0000000000000000-01")]
    [TestCase("ff-11111111111111111111111111111111-2222222222222222-01")]
    public void InvalidPersistedContextIsRejectedWithoutEchoingItsValue(string? value)
    {
        var error = Assert.Throws<InvalidOperationException>(() => OutboxTelemetry.Read(value));
        Assert.That(error!.Message, Is.EqualTo("Contexto W3C persistido na outbox invalido."));
    }

    [Test]
    public void ProducerUsesExplicitOriginalParentAndRestrictsExportedFields()
    {
        var stored = OutboxTelemetry.Capture();
        var original = OutboxTelemetry.Read(stored);
        using var recorder = new AttemptRecording();
        using var worker = new Activity("unrelated-worker").SetIdFormat(ActivityIdFormat.W3C).Start();
        var messageId = Guid.NewGuid();
        using (var attempt = OutboxTelemetry.StartAttempt(stored, messageId, null, 2))
        {
            Assert.That(attempt, Is.Not.Null);
            attempt!.AddBaggage("secret", "DO_NOT_EXPORT");
            attempt.SetTag("messaging.destination.url", "https://private.invalid/DO_NOT_EXPORT");
            attempt.SetTag("message.body", "DO_NOT_EXPORT");
            OutboxTelemetry.Finish(attempt, accepted: false);
        }
        var span = recorder.Spans.Single();
        Assert.That(span.TraceId, Is.EqualTo(original.TraceId.ToHexString()));
        Assert.That(span.ParentSpanId, Is.EqualTo(original.SpanId.ToHexString()));
        Assert.That(span.ParentSpanId, Is.Not.EqualTo(worker.SpanId.ToHexString()));
        Assert.That(span.Name, Is.EqualTo("sqs publish"));
        Assert.That(span.Kind, Is.EqualTo(ActivityKind.Producer.ToString()));
        Assert.That(span.Status, Is.EqualTo(ActivityStatusCode.Error.ToString()));
        Assert.That(span.Tags.Keys, Is.EquivalentTo(new[] { "messaging.system", "messaging.operation.name", "messaging.message.id", "messaging.operation.attempt", "error.type" }));
        Assert.That(JsonSerializer.Serialize(span), Does.Not.Contain("DO_NOT_EXPORT"));
    }
}

internal sealed record AttemptSpan(string TraceId, string SpanId, string ParentSpanId, string Name, string Kind,
    string Status, Dictionary<string, object?> Tags);

internal sealed class AttemptRecording : IDisposable
{
    public List<AttemptSpan> Spans { get; } = [];
    private readonly TracerProvider provider;
    public AttemptRecording()
    {
        provider = Sdk.CreateTracerProviderBuilder().AddSource(OutboxTelemetry.SourceName)
            .SetSampler(new AlwaysOnSampler()).AddProcessor(new SafeTraceProcessor())
            .AddProcessor(new SimpleActivityExportProcessor(new Exporter(Spans))).Build();
    }
    public void Dispose() => provider.Dispose();
    private sealed class Exporter(List<AttemptSpan> spans) : BaseExporter<Activity>
    {
        public override ExportResult Export(in Batch<Activity> batch)
        {
            foreach (var activity in batch)
                spans.Add(new(activity.TraceId.ToHexString(), activity.SpanId.ToHexString(), activity.ParentSpanId.ToHexString(),
                    activity.DisplayName, activity.Kind.ToString(), activity.Status.ToString(), activity.TagObjects.ToDictionary()));
            return ExportResult.Success;
        }
    }
}

internal static class TraceEvidence
{
    internal static void Write(string name, object observed)
    {
        var directory = Environment.GetEnvironmentVariable("OUTBOX_TRACE_EVIDENCE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(directory)) return;
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, name + ".json"), JsonSerializer.Serialize(observed, new JsonSerializerOptions { WriteIndented = true }));
    }
}
