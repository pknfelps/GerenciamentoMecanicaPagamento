using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using GerenciamentoMecanica.Observability;
using GerenciamentoMecanicaPagamento.Domain;
using GerenciamentoMecanicaPagamento.Infrastructure.Observability;
using GerenciamentoMecanicaPagamento.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace GerenciamentoMecanica.TelemetryTests;

public sealed partial class ServiceTelemetryTests
{
    [Test]
    public async Task Quote_wait_signals_export_aggregates_and_only_technical_decision_fields()
    {
        var clock = new QuoteWaitClock();
        await using var collector = new HttpEndpoint();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(Settings(collector.Url));
        builder.AddServiceObservability("mecanica-pagamento");
        builder.Services.AddMetrics().AddSingleton<TimeProvider>(clock).AddSingleton<QuoteWaitTelemetry>();
        builder.Services.AddSingleton<IQuoteWaitReader>(new ExportReader(clock));
        builder.Services.AddHostedService<QuoteWaitWorker>();
        await using var app = builder.Build();
        await app.StartAsync();
        try
        {
            var telemetry = app.Services.GetRequiredService<QuoteWaitTelemetry>();
            var quote = new Quote(Guid.NewGuid(), 10, Guid.NewGuid(), clock.Now.AddSeconds(-30),
                [new(QuoteItemType.Material, Guid.NewGuid(), Private, 1, 10, 10)]);
            telemetry.RecordDecision(quote.Decide(Guid.NewGuid(), QuoteDecisionType.RequestChanges, Private, clock.Now));
            using (var source = new ActivitySource(QuoteWaitTelemetry.MeterName))
            using (var span = source.StartActivity(Private, ActivityKind.Internal))
            {
                span!.SetTag("comment", Private);
                span.SetTag("outcome", Private);
                span.SetTag("wait_seconds", -1d);
                span.SetBaggage("secret", Private);
                span.TraceStateString = "private=" + Private;
            }
            app.Services.GetRequiredService<ILogger<ServiceTelemetryTests>>().LogInformation(
                "Campos inválidos {outcome} {operation} {issued_at} {decided_at} {wait_seconds}", Private, Private, Private, Private, Private);
            var meter = app.Services.GetRequiredService<IMeterFactory>().Create(QuoteWaitTelemetry.MeterName);
            meter.CreateCounter<long>("mecanica.quotes.synthetic").Add(1,
                new("outcome", "approved"), new("order_id", quote.OrderId.ToString()), new("comment", Private));
            var deadline = DateTime.UtcNow.AddSeconds(3);
            string metricBody;
            do
            {
                app.Services.GetRequiredService<MeterProvider>().ForceFlush(3000);
                metricBody = string.Join("", collector.Requests.Where(row => row.Path == "/v1/metrics").Select(row => Encoding.UTF8.GetString(row.Body)));
                if (metricBody.Contains("mecanica.quotes.awaiting.count")) break;
                await Task.Delay(20);
            } while (DateTime.UtcNow < deadline);
            app.Services.GetRequiredService<TracerProvider>().ForceFlush(3000);
            app.Services.GetRequiredService<LoggerProvider>().ForceFlush(3000);
            var requests = collector.Requests.ToArray();
            string Signal(string path) => string.Join("", requests.Where(row => row.Path == "/v1/" + path).Select(row => Encoding.UTF8.GetString(row.Body)));
            metricBody = Signal("metrics");
            Assert.That(metricBody, Does.Contain("mecanica.quotes.awaiting.count").And.Contain("mecanica.quotes.awaiting.oldest.age").And.Contain("mecanica.quotes.awaiting.snapshot.age").And.Contain("mecanica.quotes.decision.wait.duration"));
            Assert.That(metricBody, Does.Not.Contain(quote.OrderId.ToString()).And.Not.Contain("order_id").And.Not.Contain("quote_version"));
            Assert.That(Signal("traces"), Does.Contain("quote decision").And.Contain(quote.OrderId.ToString()).And.Contain("changes_requested"));
            Assert.That(Signal("logs"), Does.Contain(quote.OrderId.ToString()).And.Contain("issued_at").And.Contain("decided_at").And.Contain("changes_requested"));
            foreach (var name in new[] { "metrics", "traces", "logs" })
                Assert.That(Signal(name), Does.Contain("mecanica-pagamento").And.Contain("hom").And.Not.Contain(Private));
            Assert.That(requests.All(row => row.ApiKey is null), Is.True);
            QuoteWaitEvidence.Write("otel-loopback", new { receiver = "local OTLP HTTP/protobuf", service = "mecanica-pagamento", environment = "hom",
                observed_signals = requests.Select(row => row.Path).Distinct().ToArray(), private_marker_absent = true,
                business_ids_only_in_logs_and_traces = true, order_id = quote.OrderId, quote_version = quote.Version });
        }
        finally { await app.StopAsync(); }
    }

    private sealed class ExportReader(QuoteWaitClock clock) : IQuoteWaitReader
    {
        public Task<QuoteWaitSnapshot> ReadAsync(CancellationToken token) => Task.FromResult(new QuoteWaitSnapshot(2, clock.Now.AddSeconds(-90), clock.Now));
    }
}
