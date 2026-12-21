using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Text.Json;
using GerenciamentoMecanicaPagamento.Infrastructure.Observability;
using Microsoft.Extensions.DependencyInjection;

namespace GerenciamentoMecanicaPagamento.Tests;

internal sealed record QuoteWaitPoint(string Name, double Value, Dictionary<string, object?> Tags);

internal sealed class QuoteWaitRecording : IDisposable
{
    private readonly MeterListener listener = new();
    internal ConcurrentQueue<QuoteWaitPoint> Points { get; } = new();
    internal Action<QuoteWaitPoint>? AfterMeasurement { get; set; }
    internal QuoteWaitRecording(bool gauges = true)
    {
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter.Name == QuoteWaitTelemetry.MeterName && (gauges || !instrument.Name.StartsWith("mecanica.quotes.awaiting.")))
                observer.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(new(instrument.Name, value, tags.ToArray().ToDictionary())));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(new(instrument.Name, value, tags.ToArray().ToDictionary())));
        listener.Start();
    }
    private void Add(QuoteWaitPoint point) { Points.Enqueue(point); AfterMeasurement?.Invoke(point); }
    internal QuoteWaitPoint[] Observe()
    {
        var start = Points.Count;
        listener.RecordObservableInstruments();
        return Points.Skip(start).ToArray();
    }
    internal IEnumerable<QuoteWaitPoint> Durations => Points.Where(point => point.Name == "mecanica.quotes.decision.wait.duration");
    internal IEnumerable<QuoteWaitPoint> Failures => Points.Where(point => point.Name == "mecanica.quotes.telemetry.failures");
    public void Dispose() => listener.Dispose();
}

internal sealed class QuoteWaitClock : TimeProvider
{
    internal DateTimeOffset Now { get; set; } = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
    internal void Advance(int seconds) => Now = Now.AddSeconds(seconds);
}

internal static class QuoteWaitTestServices
{
    internal static ServiceProvider Build(QuoteWaitClock clock) => new ServiceCollection().AddLogging().AddMetrics()
        .AddSingleton<TimeProvider>(clock).AddSingleton<QuoteWaitTelemetry>().BuildServiceProvider();
}

internal static class QuoteWaitEvidence
{
    internal static void Write(string name, object observed)
    {
        var folder = Environment.GetEnvironmentVariable("QUOTE_WAIT_EVIDENCE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(folder)) return;
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, name + ".json"), JsonSerializer.Serialize(observed,
            new JsonSerializerOptions { WriteIndented = true }));
    }
}
