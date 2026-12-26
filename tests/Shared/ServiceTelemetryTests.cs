using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using GerenciamentoMecanica.Observability;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace GerenciamentoMecanica.TelemetryTests;

[TestFixture, NonParallelizable]
public sealed partial class ServiceTelemetryTests
{
    private const string Private = "PRIVATE_SENTINEL_DO_NOT_EXPORT";
    private static string Service => typeof(ServiceTelemetry).Assembly.GetName().Name switch
    {
        "GerenciamentoMecanicaAtendimento" => "mecanica-atendimento",
        "GerenciamentoMecanicaOS" => "mecanica-os",
        "GerenciamentoMecanicaOS.Compositor" => "mecanica-compositor",
        "GerenciamentoMecanicaCatalogoEstoque" => "mecanica-catalogo-estoque",
        _ => "mecanica-pagamento"
    };

    [TestCase("OTEL_EXPORTER_OTLP_HEADERS", "api-key=private")]
    [TestCase("OTEL_EXPORTER_OTLP_LOGS_ENDPOINT", "http://localhost:4318")]
    [TestCase("OTEL_EXPORTER_OTLP_ENDPOINT", "http://user:private@localhost:4318")]
    [TestCase("OTEL_EXPORTER_OTLP_ENDPOINT", "http://localhost:4318/?token=private")]
    [TestCase("OTEL_EXPORTER_OTLP_PROTOCOL", "grpc")]
    [TestCase("Runtime:Environment", "production")]
    public void Rejects_credentials_and_incompatible_configuration(string key, string value)
    {
        var values = Settings("http://127.0.0.1:4318");
        values[key] = value;
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        Assert.Throws<InvalidOperationException>(() => TelemetrySettings.Read(config, Service, typeof(ServiceTelemetry).Assembly));
    }

    [Test]
    public void Propagates_only_W3C_context_and_discards_untrusted_metadata()
    {
        var propagator = new W3COnlyPropagator();
        var incoming = new Dictionary<string, string>
        {
            ["traceparent"] = "00-11111111111111111111111111111111-2222222222222222-01",
            ["tracestate"] = "private=" + Private, ["baggage"] = "email=" + Private
        };
        var extracted = propagator.Extract(default, incoming, (values, key) => values.TryGetValue(key, out var value) ? [value] : []);
        var outgoing = new Dictionary<string, string>();
        propagator.Inject(extracted, outgoing, (values, key, value) => values[key] = value);
        Assert.Multiple(() =>
        {
            Assert.That(extracted.ActivityContext.TraceId.ToHexString(), Is.EqualTo(new string('1', 32)));
            Assert.That(extracted.ActivityContext.TraceState, Is.Null.Or.Empty);
            Assert.That(extracted.Baggage.GetBaggage(), Is.Empty);
            Assert.That(outgoing.Keys, Is.EquivalentTo(new[] { "traceparent" }));
        });
        incoming["traceparent"] = "invalid";
        Assert.That(propagator.Extract(default, incoming, (values, key) => values.TryGetValue(key, out var value) ? [value] : []).ActivityContext.TraceId, Is.EqualTo(default(ActivityTraceId)));
    }

    [Test]
    public void Removes_sensitive_span_fields_events_links_and_error_descriptions()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "telemetry-unit",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        using var source = new ActivitySource("telemetry-unit");
        using var activity = source.StartActivity(Private, ActivityKind.Internal, default(ActivityContext),
            links: [new ActivityLink(new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded, "private=" + Private),
                new ActivityTagsCollection { { "private", Private } })])!;
        activity.SetTag("url.full", "https://example.invalid/customer?document=" + Private);
        activity.SetTag("db.query.text", Private);
        activity.SetBaggage("credential", Private);
        activity.TraceStateString = "private=" + Private;
        activity.SetStatus(ActivityStatusCode.Error, Private);
        activity.AddEvent(new ActivityEvent(Private, tags: new ActivityTagsCollection { { "exception.stacktrace", Private } }));
        new SafeTraceProcessor().OnEnd(activity);
        Assert.Multiple(() =>
        {
            Assert.That(activity.TagObjects, Is.Empty);
            Assert.That(activity.Baggage, Is.Empty);
            Assert.That(activity.TraceStateString, Is.Null.Or.Empty);
            Assert.That(activity.DisplayName, Is.EqualTo("operation"));
            Assert.That(activity.StatusDescription, Is.EqualTo(ServiceTelemetry.SafeError));
            Assert.That(string.Join(',', activity.Events.SelectMany(item => item.Tags).Select(pair => pair.Value)), Does.Not.Contain(Private));
            Assert.That(activity.Events.Single().Name, Is.EqualTo("technical-event"));
            Assert.That(activity.Links.Single().Tags ?? [], Is.Empty);
            Assert.That(activity.Links.Single().Context.TraceState, Is.Null.Or.Empty);
        });
    }

    [Test]
    public void Logs_keep_only_technical_identifiers_and_exception_type()
    {
        var id = Guid.NewGuid();
        var fields = ServiceTelemetry.LogFields(new Dictionary<string, object?>
        {
            ["OrderId"] = id, ["message_id"] = Private, ["document"] = Private,
            ["Authorization"] = Private, ["quote_version"] = 2, ["{OriginalFormat}"] = Private
        }, new InvalidOperationException(Private)).ToDictionary();
        Assert.That(fields.Keys, Is.EquivalentTo(new[] { "order_id", "quote_version", "exception.type" }));
        Assert.That(fields["order_id"], Is.EqualTo(id.ToString()));
        Assert.That(fields["exception.type"], Is.EqualTo(typeof(InvalidOperationException).FullName));
        Assert.That(string.Join(',', fields.Values), Does.Not.Contain(Private));
    }

    [Test]
    public async Task Real_HTTP_calls_export_all_three_signals_without_private_data()
    {
        using var resourceOverride = new EnvironmentOverride("OTEL_RESOURCE_ATTRIBUTES", "service.name=" + Private + ",secret=" + Private);
        await using var collector = new HttpEndpoint();
        await using var dependency = new HttpEndpoint();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "TelemetryTest" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(Settings(collector.Url));
        builder.AddServiceObservability(Service);
        builder.Services.AddHttpClient("dependency");
        await using var app = builder.Build();
        app.MapGet("/telemetry/{id}", async (string id, IHttpClientFactory clients, ILogger<ServiceTelemetryTests> logger) =>
        {
            Activity.Current!.SetTag("url.full", id);
            Activity.Current.SetBaggage("secret", Private);
            Activity.Current.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection { { "exception.message", Private } }));
            logger.LogError(new InvalidOperationException(Private), "Document {Document} Token {Token}", Private, Private);
            using var http = clients.CreateClient("dependency");
            using var request = new HttpRequestMessage(HttpMethod.Get, dependency.Url + "customer?document=" + Private);
            request.Headers.Add("Authorization", "Bearer " + Private);
            using var response = await http.SendAsync(request);
            return Results.Ok(new { success = response.IsSuccessStatusCode });
        });
        app.MapGet("/health/live", () => Results.Ok()).DisableHttpMetrics();
        await app.StartAsync();
        try
        {
            using var http = new HttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, app.Urls.Single() + "/telemetry/" + Private + "?document=" + Private);
            request.Headers.Add("traceparent", "00-11111111111111111111111111111111-2222222222222222-01");
            request.Headers.Add("tracestate", "private=" + Private);
            request.Headers.Add("baggage", "email=" + Private);
            using (SuppressInstrumentationScope.Begin())
            using (var response = await http.SendAsync(request))
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            app.Services.GetRequiredService<TracerProvider>().ForceFlush(3000);
            app.Services.GetRequiredService<MeterProvider>().ForceFlush(3000);
            app.Services.GetService<LoggerProvider>()?.ForceFlush(3000);
            var deadline = Stopwatch.StartNew();
            // Kestrel can finish its server activity just after the response body reaches HttpClient.
            while (deadline.Elapsed < TimeSpan.FromSeconds(7))
            {
                app.Services.GetRequiredService<TracerProvider>().ForceFlush(3000);
                if (collector.Requests.Select(item => item.Path).Distinct().Count() == 3 &&
                    collector.Requests.Any(item => item.Path == "/v1/traces" && Encoding.UTF8.GetString(item.Body).Contains("/telemetry/{id}"))) break;
                await Task.Delay(25);
            }
            var requests = collector.Requests.ToArray();
            Assert.That(requests.Select(item => item.Path).Distinct(), Is.EquivalentTo(new[] { "/v1/traces", "/v1/metrics", "/v1/logs" }));
            foreach (var signal in new[] { "/v1/traces", "/v1/metrics", "/v1/logs" })
            {
                var body = string.Join("", requests.Where(item => item.Path == signal).Select(item => Encoding.UTF8.GetString(item.Body)));
                Assert.Multiple(() =>
                {
                    Assert.That(body, Does.Contain(Service));
                    Assert.That(body, Does.Contain("deployment.environment.name").And.Contain("hom"));
                    Assert.That(body, Does.Contain("k8s.pod.uid"));
                    Assert.That(body, Does.Not.Contain(Private), signal + " leaked private input");
                });
            }
            var outbound = dependency.Requests.Single();
            Assert.That(outbound.Traceparent, Does.StartWith("00-11111111111111111111111111111111-"));
            Assert.That(outbound.Traceparent, Does.Not.Contain("-2222222222222222-"));
            Assert.That(outbound.Tracestate, Is.Null.Or.Empty);
            Assert.That(outbound.Baggage, Is.Null.Or.Empty);
            var traces = string.Join("", requests.Where(item => item.Path == "/v1/traces").Select(item => Encoding.UTF8.GetString(item.Body)));
            Assert.That(traces, Does.Contain("/telemetry/{id}").And.Contain("HTTP GET"));
            Assert.That(requests.All(item => item.ApiKey is null), Is.True);
            collector.Requests.Clear();
            using (SuppressInstrumentationScope.Begin())
            using (var response = await http.GetAsync(app.Urls.Single() + "/health/live")) Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            app.Services.GetRequiredService<TracerProvider>().ForceFlush(3000);
            Assert.That(collector.Requests.Any(item => item.Path == "/v1/traces"), Is.False, "Health probe should not emit a trace.");
        }
        finally { await app.StopAsync(); }
    }

#if POSTGRES_TELEMETRY
    [Test]
    public async Task Real_PostgreSQL_dependency_exports_a_span_without_SQL_or_values()
    {
        await using var database = new Testcontainers.PostgreSql.PostgreSqlBuilder("postgres:16.15").Build();
        await database.StartAsync();
        await using var collector = new HttpEndpoint();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "TelemetryTest" });
        builder.Configuration.AddInMemoryCollection(Settings(collector.Url));
        builder.AddServiceObservability(Service);
        await using var app = builder.Build();
        var traces = app.Services.GetRequiredService<TracerProvider>();
        await using (var connection = new Npgsql.NpgsqlConnection(database.GetConnectionString()))
        {
            await connection.OpenAsync();
            await using var command = new Npgsql.NpgsqlCommand("SELECT '" + Private + "'::text", connection);
            Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(Private));
        }
        traces.ForceFlush(3000);
        var bytes = string.Join("", collector.Requests.Where(item => item.Path == "/v1/traces").Select(item => Encoding.UTF8.GetString(item.Body)));
        Assert.That(bytes, Does.Contain("postgresql").And.Contain(Service));
        Assert.That(bytes, Does.Not.Contain(Private).And.Not.Contain("db.query.text").And.Not.Contain("db.connection_string"));
    }
#endif

    private static Dictionary<string, string?> Settings(string endpoint) => new()
    {
        ["Telemetry:Enabled"] = "true", ["Runtime:Environment"] = "hom",
        ["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint, ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
        ["OTEL_RESOURCE_ATTRIBUTES"] = "private=" + Private,
        ["K8S_POD_UID"] = "33333333-3333-4333-8333-333333333333", ["K8S_CONTAINER_NAME"] = "test-container"
    };

    private sealed record Received(string Path, byte[] Body, string? Traceparent, string? Tracestate, string? Baggage, string? ApiKey);
    private sealed class EnvironmentOverride(string key, string value) : IDisposable
    {
        private readonly string? previous = Set(key, value);
        private static string? Set(string key, string value)
        {
            var previous = Environment.GetEnvironmentVariable(key);
            Environment.SetEnvironmentVariable(key, value);
            return previous;
        }
        public void Dispose() => Environment.SetEnvironmentVariable(key, previous);
    }
    private sealed class HttpEndpoint : IAsyncDisposable
    {
        private readonly HttpListener listener = new();
        private volatile bool stopping;
        private readonly Task loop;
        public string Url { get; }
        public ConcurrentQueue<Received> Requests { get; } = new();
        public HttpEndpoint()
        {
            using var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            var port = ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
            Url = $"http://127.0.0.1:{port}/";
            listener.Prefixes.Add(Url);
            listener.Start();
            loop = Task.Run(async () =>
            {
                while (listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await listener.GetContextAsync(); } catch (Exception) when (stopping) { break; }
                    using var body = new MemoryStream();
                    await context.Request.InputStream.CopyToAsync(body);
                    Requests.Enqueue(new(context.Request.Url!.AbsolutePath, body.ToArray(), context.Request.Headers["traceparent"],
                        context.Request.Headers["tracestate"], context.Request.Headers["baggage"], context.Request.Headers["api-key"]));
                    context.Response.StatusCode = 200;
                    context.Response.ContentType = "application/x-protobuf";
                    context.Response.ContentLength64 = 0;
                    context.Response.Close();
                }
            });
        }
        public async ValueTask DisposeAsync() { stopping = true; listener.Stop(); await loop; listener.Close(); }
    }
}

public sealed partial class ServiceTelemetryTests
{
    [Test]
    public void ConsumerSpanRetainsItsIdentifiersAfterTheServiceExportProcessor()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Mecanica.Inbox",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        using var source = new ActivitySource("Mecanica.Inbox");
        using var activity = source.StartActivity("sqs process", ActivityKind.Consumer);
        var messageId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        activity!.SetTag("message_id", messageId.ToString());
        activity.SetTag("order_id", orderId.ToString());
        activity!.SetTag("private", Private);
        activity.SetTag("messaging.operation.outcome", "acknowledged");
        new SafeTraceProcessor().OnEnd(activity);
        Assert.That(activity.DisplayName, Is.EqualTo("sqs process"));
        Assert.That(activity.GetTagItem("message_id"), Is.EqualTo(messageId.ToString()));
        Assert.That(activity.GetTagItem("order_id"), Is.EqualTo(orderId.ToString()));
        Assert.That(activity.GetTagItem("private"), Is.Null);
    }
}
