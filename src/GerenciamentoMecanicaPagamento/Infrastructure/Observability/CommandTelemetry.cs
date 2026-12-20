using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using System.Diagnostics;

namespace GerenciamentoMecanicaPagamento.Infrastructure.Observability;

// Resolve the SDK without starting HTTP listeners, hosted workers or business polling.
// The host owns these providers; a short command only flushes before it exits.
internal sealed class CommandTelemetry : IDisposable
{
    private readonly TracerProvider? traces;
    private readonly MeterProvider? metrics;
    private readonly LoggerProvider? logs;
    internal CommandTelemetry(IServiceProvider services)
    {
        traces = services.GetService<TracerProvider>();
        metrics = services.GetService<MeterProvider>();
        logs = services.GetService<LoggerProvider>();
    }

    public void Dispose()
    {
        var elapsed = Stopwatch.StartNew();
        foreach (var flush in new Func<int, bool>[]
        {
            timeout => traces?.ForceFlush(timeout) ?? true,
            timeout => metrics?.ForceFlush(timeout) ?? true,
            timeout => logs?.ForceFlush(timeout) ?? true
        })
        {
            var remaining = 3000 - (int)elapsed.ElapsedMilliseconds;
            if (remaining <= 0) break;
            try { flush(remaining); } catch { /* A confirmed command result remains authoritative. */ }
        }
    }
}
