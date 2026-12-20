using System.Text;
using GerenciamentoMecanicaPagamento.Infrastructure.Observability;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using GerenciamentoMecanica.Observability;

namespace GerenciamentoMecanica.TelemetryTests;

public sealed partial class ServiceTelemetryTests
{
    [Test]
    public async Task OperationalCommandInitializesAndFlushesAllSignalsWithoutStartingTheHost()
    {
        await using var collector = new HttpEndpoint();
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(Settings(collector.Url));
        builder.AddServiceObservability(Service);
        builder.Services.AddHostedService<MustNotStart>();
        await using var app = builder.Build();
        var order = Guid.NewGuid();
        using (new CommandTelemetry(app.Services))
            OperationSignals.Record("quote.compensate", "compensation_requested",
                correlation: new(OrderId: order, OperationId: Guid.NewGuid(), QuoteVersion: 2),
                logger: app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("CommandSignals"));
        foreach (var signal in new[] { "traces", "metrics", "logs" })
        {
            var body = string.Join("", collector.Requests.Where(x => x.Path == "/v1/" + signal).Select(x => Encoding.UTF8.GetString(x.Body)));
            Assert.That(body, Does.Contain("quote.compensate").And.Contain("compensation_requested"), signal);
            if (signal == "metrics") Assert.That(body, Does.Not.Contain(order.ToString()));
            else Assert.That(body, Does.Contain(order.ToString()));
        }
    }

    private sealed class MustNotStart : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("Command must not start a host.");
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Test]
    public async Task OperationalSignalsReachAllThreeOtlpPipelinesWithoutMetricCaseIdentifiers()
    {
        await using var collector = new HttpEndpoint();
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(Settings(collector.Url));
        builder.AddServiceObservability(Service);
        await using var app = builder.Build();
        var traces = app.Services.GetRequiredService<TracerProvider>();
        var metrics = app.Services.GetRequiredService<MeterProvider>();
        var logs = app.Services.GetRequiredService<LoggerProvider>();
        var order = Guid.NewGuid(); var message = Guid.NewGuid();
        OperationSignals.Record("outbox.publish", "failed", "FAILED", 5, new(order, message),
            logger: app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("OperationalSignals"));
        traces.ForceFlush(3000); metrics.ForceFlush(3000); logs.ForceFlush(3000);
        foreach (var signal in new[] { "traces", "metrics", "logs" })
        {
            var data = string.Join("", collector.Requests.Where(x => x.Path == "/v1/" + signal).Select(x => Encoding.UTF8.GetString(x.Body)));
            Assert.That(data, Does.Contain("outbox.publish").And.Contain("FAILED").And.Contain("operational_state"), signal);
            Assert.That(data, Does.Not.Contain(Private));
            if (signal == "metrics")
            {
                Assert.That(data, Does.Contain(OperationSignals.TerminalFailures));
                Assert.That(data, Does.Not.Contain(order.ToString()).And.Not.Contain(message.ToString()));
            }
            else Assert.That(data, Does.Contain(order.ToString()).And.Contain(message.ToString()));
        }
        Assert.That(collector.Requests.All(x => x.ApiKey is null), Is.True);
    }
}
