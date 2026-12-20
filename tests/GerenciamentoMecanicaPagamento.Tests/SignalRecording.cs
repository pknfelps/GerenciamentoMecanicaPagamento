using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using GerenciamentoMecanica.Observability;

namespace GerenciamentoMecanica.SignalTesting;

internal sealed class SignalRecording : IDisposable
{
    private readonly MeterListener meter = new();
    private readonly ActivityListener traces;
    internal ConcurrentQueue<Sample> Samples { get; } = new();
    internal ConcurrentQueue<Activity> Spans { get; } = new();
    internal SignalRecording()
    {
        meter.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == OperationSignals.MeterName) listener.EnableMeasurementEvents(instrument);
        };
        meter.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            Samples.Enqueue(new(instrument.Name, value, tags.ToArray().ToDictionary(x => x.Key, x => x.Value))));
        meter.Start();
        traces = new ActivityListener
        {
            ShouldListenTo = source => source.Name == OperationSignals.MeterName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => Spans.Enqueue(activity)
        };
        ActivitySource.AddActivityListener(traces);
    }
    internal long Count(string metric, string operation, string? outcome = null) => Samples.Where(s =>
        s.Name == metric && Equals(s.Tags.GetValueOrDefault("operation"), operation) &&
        (outcome is null || Equals(s.Tags.GetValueOrDefault("outcome"), outcome))).Sum(s => s.Value);
    internal void Evidence(string scenario)
    {
        var value = new { scenario, metrics = Samples.ToArray(), spans = Spans.Select(s => new
        {
            trace_id = s.TraceId.ToString(), span_id = s.SpanId.ToString(), status = s.Status.ToString(),
            tags = s.TagObjects.ToDictionary(x => x.Key, x => x.Value)
        }).ToArray() };
        var json = JsonSerializer.Serialize(value);
        TestContext.Out.WriteLine(json);
        if (Environment.GetEnvironmentVariable("REQ10_EVIDENCE_DIR") is { Length: > 0 } root)
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, scenario + ".json"), json);
        }
    }
    public void Dispose() { meter.Dispose(); traces.Dispose(); }
    internal sealed record Sample(string Name, long Value, Dictionary<string, object?> Tags);
}
