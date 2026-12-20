using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace GerenciamentoMecanica.Observability;

// Kept as the same versioned source in each owner, like the other Shared adapters.
internal static class ServiceTelemetry
{
    internal const string SafeMessage = "Evento tecnico registrado.";
    internal const string SafeError = "Falha tecnica na operacao.";
    internal const string RouteProperty = "mecanica.telemetry.route";
    private static readonly HashSet<string> Methods = ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS"];

    public static WebApplicationBuilder AddServiceObservability(this WebApplicationBuilder builder, string serviceName)
    {
        var settings = TelemetrySettings.Read(builder.Configuration, serviceName, typeof(ServiceTelemetry).Assembly);
        // Console and OTLP receive the same restricted structured fields; never call a raw formatter.
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new SafeConsoleProvider(serviceName, settings.Environment));
        // .NET 9+ HttpClient uses the BCL propagator independently of the SDK propagator.
        DistributedContextPropagator.Current = new W3COnlyDistributedPropagator();
        if (!settings.Enabled)
            return builder;

        Sdk.SetDefaultTextMapPropagator(new W3COnlyPropagator());
        builder.Services.AddHttpContextAccessor();
        var accessor = new HttpContextAccessor();
        ResourceBuilder Resource() => ResourceBuilder.CreateEmpty()
            .AddService(serviceName, serviceNamespace: "mecanica", serviceVersion: settings.Version,
                        autoGenerateServiceInstanceId: false)
            .AddTelemetrySdk().AddAttributes(settings.Attributes);
        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.Clear().AddAttributes(Resource().Build().Attributes))
            .WithTracing(traces => traces
                .SetSampler(new ProbeSampler(accessor))
                .AddSource("Npgsql", "Mecanica.*")
                .AddAspNetCoreInstrumentation(options =>
                {
                    options.Filter = context => !IsProbe(context.Request.Path);
                    options.RecordException = false;
                    options.EnrichWithHttpResponse = (activity, response) =>
                        activity.SetCustomProperty(RouteProperty,
                            (response.HttpContext.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched");
                })
                .AddHttpClientInstrumentation(options =>
                {
                    options.RecordException = false;
                    options.FilterHttpRequestMessage = request =>
                        !IsProbe(accessor.HttpContext?.Request.Path) &&
                        !IsProbe(request.RequestUri?.AbsolutePath) && !settings.IsExport(request.RequestUri);
                    options.EnrichWithHttpRequestMessage = (activity, request) =>
                        activity.SetTag("peer.service", Dependency(request.RequestUri));
                })
                .AddProcessor(new SafeTraceProcessor())
                .AddOtlpExporter(options => Configure(options, settings, "traces")))
            .WithMetrics(metrics => metrics
                .AddMeter("Microsoft.AspNetCore.Hosting", "System.Runtime", "Npgsql", "Mecanica.Operations", "Mecanica.Integrations", "Mecanica.Quotes")
                .AddView("http.*", new MetricStreamConfiguration
                {
                    TagKeys = ["http.request.method", "http.route", "http.response.status_code", "network.protocol.version", "error.type"]
                })
                .AddView("db.*", new MetricStreamConfiguration { TagKeys = ["db.system.name", "db.operation.name", "error.type"] })
                .AddView("mecanica.integrations.*", new MetricStreamConfiguration { TagKeys = ["integration", "operation", "purpose", "outcome"] })
                .AddView(QuoteMetricView)
                .AddView("mecanica.operations.*", new MetricStreamConfiguration { TagKeys = ["operation", "outcome", "operational_state"] })
                .SetExemplarFilter(ExemplarFilterType.AlwaysOff)
                .AddOtlpExporter((options, reader) =>
                {
                    Configure(options, settings, "metrics");
                    reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = 30000;
                    reader.PeriodicExportingMetricReaderOptions.ExportTimeoutMilliseconds = 3000;
                    reader.TemporalityPreference = MetricReaderTemporalityPreference.Delta;
                }));
        builder.Logging.AddOpenTelemetry(options =>
        {
            options.SetResourceBuilder(Resource());
            options.IncludeScopes = false;
            options.IncludeFormattedMessage = false;
            options.ParseStateValues = true;
            options.AddProcessor(new SafeLogProcessor());
            options.AddOtlpExporter(exporter => Configure(exporter, settings, "logs"));
        });
        builder.Logging.AddFilter<OpenTelemetryLoggerProvider>(null, LogLevel.Information);
        return builder;
    }

    internal static MetricStreamConfiguration? QuoteMetricView(Instrument instrument)
    {
        if (instrument.Meter.Name != "Mecanica.Quotes") return null;
        string[] tags = ["outcome", "operation"];
        return instrument is Histogram<double>
            ? new ExplicitBucketHistogramConfiguration
            {
                TagKeys = tags,
                Boundaries = [0, 1, 5, 15, 30, 60, 120, 300, 600, 1800, 3600, 7200, 14400, 28800, 86400, 172800, 604800]
            }
            : new MetricStreamConfiguration { TagKeys = tags };
    }

    private static void Configure(OtlpExporterOptions options, TelemetrySettings settings, string signal)
    {
        options.Endpoint = new Uri(settings.Endpoint!.AbsoluteUri.TrimEnd('/') + "/v1/" + signal);
        options.Protocol = OtlpExportProtocol.HttpProtobuf;
        options.TimeoutMilliseconds = 3000;
        options.Headers = null;
    }

    internal static bool IsProbe(string? path) => path is not null &&
        (path.Equals("/health", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/health/", StringComparison.OrdinalIgnoreCase));

    internal static string Method(string? value) => value is not null && Methods.Contains(value) ? value : "OTHER";

    private static string Dependency(Uri? uri)
    {
        var host = uri?.Host ?? "";
        foreach (var name in new[] { "atendimento", "os", "catalogo-estoque", "pagamento", "compositor" })
            if (host == name || host.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase))
                return "mecanica-" + name;
        return host == "api.mercadopago.com" ? "mercado-pago"
            : host.EndsWith(".amazonaws.com", StringComparison.OrdinalIgnoreCase) ? "aws" : "http-dependency";
    }

    internal static List<KeyValuePair<string, object?>> LogFields(IEnumerable<KeyValuePair<string, object?>>? values, Exception? error)
    {
        var fields = new Dictionary<string, object?>();
        foreach (var pair in values ?? [])
        {
            var key = pair.Key.ToLowerInvariant().Replace("orderid", "order_id").Replace("messageid", "message_id")
                .Replace("operationid", "operation_id").Replace("chargeid", "charge_id").Replace("quoteversion", "quote_version");
            if (key is "order_id" or "message_id" or "operation_id" or "charge_id" &&
                Guid.TryParse(pair.Value?.ToString(), out var id))
                fields[key] = id.ToString();
            else if (key == "notification_key" && OperationSignals.NotificationKey(pair.Value as string)) fields[key] = pair.Value;
            else if (key == "operation" && OperationSignals.Operation(pair.Value as string)) fields[key] = pair.Value;
            else if (key == "outcome" && OperationSignals.Outcome(pair.Value as string)) fields[key] = pair.Value;
            else if (key == "operational_state" && OperationSignals.State(pair.Value as string)) fields[key] = pair.Value;
            else if (key == "attempt" && pair.Value is int count && count > 0) fields[key] = count;
            else if (key == "quote_version" && int.TryParse(pair.Value?.ToString(), out var version) && version > 0)
                fields[key] = version;
            else if (key == "outcome" && pair.Value is string outcome && outcome is "approved" or "rejected" or "changes_requested" or "failure") fields[key] = outcome;
            else if (key == "notification_key" && OperationSignals.NotificationKey(pair.Value as string)) fields[key] = pair.Value;
            else if (key == "operation" && pair.Value is string operation && operation is "record_decision" or "collect_waiting") fields[key] = operation;
            else if (key == "wait_seconds" && pair.Value is double seconds && double.IsFinite(seconds) && seconds >= 0) fields[key] = seconds;
            else if (key is "issued_at" or "decided_at" && pair.Value is DateTime { Kind: DateTimeKind.Utc } at && at != DateTime.MinValue && at != DateTime.MaxValue) fields[key] = at;
        }
        if (error is not null)
            fields["exception.type"] = error.GetType().FullName;
        return fields.ToList();
    }
}

internal sealed record TelemetrySettings(bool Enabled, Uri? Endpoint, string Environment, string Version,
                                        KeyValuePair<string, object>[] Attributes)
{
    public static TelemetrySettings Read(IConfiguration config, string serviceName, Assembly assembly)
    {
        var enabledText = config["Telemetry:Enabled"] ?? "false";
        if (!bool.TryParse(enabledText, out var enabled))
            throw new InvalidOperationException("Ativacao da telemetria invalida.");
        var environment = config["Runtime:Environment"] ?? "local";
        if (environment is not ("local" or "hom" or "prd"))
            throw new InvalidOperationException("Ambiente da telemetria invalido.");
        Uri? endpoint = null;
        if (enabled)
        {
            foreach (var signal in new[] { "", "TRACES_", "METRICS_", "LOGS_" })
                if (!string.IsNullOrEmpty(config[$"OTEL_EXPORTER_OTLP_{signal}HEADERS"]) ||
                    (signal.Length > 0 && (config[$"OTEL_EXPORTER_OTLP_{signal}ENDPOINT"] is not null || config[$"OTEL_EXPORTER_OTLP_{signal}PROTOCOL"] is not null)))
                    throw new InvalidOperationException("Use o Collector unico, sem credenciais ou overrides por sinal.");
            if (config["OTEL_EXPORTER_OTLP_PROTOCOL"] is { } protocol && protocol != "http/protobuf")
                throw new InvalidOperationException("O Collector exige OTLP HTTP/protobuf.");
            if (!Uri.TryCreate(config["OTEL_EXPORTER_OTLP_ENDPOINT"], UriKind.Absolute, out endpoint) ||
                endpoint.Scheme is not ("http" or "https") || endpoint.UserInfo.Length > 0 || endpoint.Query.Length > 0 || endpoint.Fragment.Length > 0)
                throw new InvalidOperationException("Endpoint do Collector invalido.");
        }
        var metadata = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+', 2).ElementAtOrDefault(1);
        var version = metadata is { Length: >= 40 } && metadata[..40].All(Uri.IsHexDigit) ? metadata[..40].ToLowerInvariant() : "local";
        var attrs = new List<KeyValuePair<string, object>> { new("deployment.environment.name", environment) };
        if (config["K8S_POD_UID"] is { Length: > 0 } uid)
        {
            if (!Guid.TryParse(uid, out var podId)) throw new InvalidOperationException("Identificador do Pod invalido.");
            attrs.Add(new("k8s.pod.uid", podId.ToString()));
        }
        if (config["K8S_CONTAINER_NAME"] is { Length: > 0 } container)
        {
            if (container.Length > 63 || container.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-')))
                throw new InvalidOperationException("Nome do container invalido.");
            attrs.Add(new("k8s.container.name", container));
        }
        return new(enabled, endpoint, environment, version, attrs.ToArray());
    }

    internal bool IsExport(Uri? uri) => uri is not null && Endpoint is not null &&
        uri.Scheme == Endpoint.Scheme && uri.Authority == Endpoint.Authority &&
        uri.AbsolutePath.StartsWith(Endpoint.AbsolutePath.TrimEnd('/') + "/v1/", StringComparison.Ordinal);
}

internal sealed class W3COnlyPropagator : TextMapPropagator
{
    private readonly TraceContextPropagator w3c = new();
    public override ISet<string> Fields { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "traceparent" };
    private static PropagationContext Clean(ActivityContext context) => new(new ActivityContext(context.TraceId, context.SpanId, context.TraceFlags, isRemote: context.IsRemote), default);
    public override PropagationContext Extract<T>(PropagationContext context, T carrier, Func<T, string, IEnumerable<string>?> getter) =>
        Clean(w3c.Extract(Clean(context.ActivityContext), carrier,
            (value, key) => key.Equals("tracestate", StringComparison.OrdinalIgnoreCase) ? [] : getter(value, key)).ActivityContext);
    public override void Inject<T>(PropagationContext context, T carrier, Action<T, string, string> setter) => w3c.Inject(Clean(context.ActivityContext), carrier, setter);
}

internal sealed class W3COnlyDistributedPropagator : DistributedContextPropagator
{
    private readonly DistributedContextPropagator parser = CreateDefaultPropagator();
    public override IReadOnlyCollection<string> Fields { get; } = ["traceparent"];
    public override void Inject(Activity? activity, object? carrier, PropagatorSetterCallback? setter)
    {
        if (activity?.IdFormat == ActivityIdFormat.W3C && activity.Id is { } id) setter?.Invoke(carrier, "traceparent", id);
    }
    public override void ExtractTraceIdAndState(object? carrier, PropagatorGetterCallback? getter, out string? traceId, out string? traceState)
    {
        parser.ExtractTraceIdAndState(carrier, getter, out traceId, out _);
        traceState = null;
    }
    public override IEnumerable<KeyValuePair<string, string?>>? ExtractBaggage(object? carrier, PropagatorGetterCallback? getter) => [];
}

internal sealed class ProbeSampler(IHttpContextAccessor accessor) : Sampler
{
    private readonly Sampler parent = new ParentBasedSampler(new AlwaysOnSampler());
    public override SamplingResult ShouldSample(in SamplingParameters parameters) =>
        ServiceTelemetry.IsProbe(accessor.HttpContext?.Request.Path) ? new(SamplingDecision.Drop) : parent.ShouldSample(parameters);
}

internal sealed class SafeTraceProcessor : BaseProcessor<Activity>
{
    public override void OnEnd(Activity activity)
    {
        var quote = activity.Source.Name == "Mecanica.Quotes" && activity.Kind == ActivityKind.Internal;
        var quoteFields = quote ? ServiceTelemetry.LogFields(activity.TagObjects, null) : [];
        var operational = activity.Source.Name == OperationSignals.MeterName && activity.Kind == ActivityKind.Internal;
        var operationalFields = operational ? ServiceTelemetry.LogFields(activity.TagObjects, null) : [];
        var database = activity.Source.Name == "Npgsql";
        var method = ServiceTelemetry.Method(activity.GetTagItem("http.request.method") as string);
        var status = activity.GetTagItem("http.response.status_code");
        var peer = activity.GetTagItem("peer.service") as string;
        var databaseOperation = activity.GetTagItem("db.operation.name") as string;
        var outbox = activity.Source.Name == "Mecanica.Outbox" && activity.Kind == ActivityKind.Producer;
        var messageId = activity.GetTagItem("messaging.message.id") as string;
        var orderId = activity.GetTagItem("order_id") as string;
        var attempt = activity.GetTagItem("messaging.operation.attempt");
        foreach (var tag in activity.TagObjects.ToArray()) activity.SetTag(tag.Key, null);
        foreach (var item in activity.Baggage.ToArray()) activity.SetBaggage(item.Key, null);
        activity.TraceStateString = null;
        if (quote)
        {
            activity.DisplayName = "quote decision";
            foreach (var field in quoteFields) activity.SetTag(field.Key, field.Value);
        }
        else if (operational)
        {
            activity.DisplayName = "operation result";
            foreach (var field in operationalFields) activity.SetTag(field.Key, field.Value);
        }
        else if (outbox)
        {
            activity.DisplayName = "sqs publish";
            activity.SetTag("messaging.system", "aws_sqs");
            activity.SetTag("messaging.operation.name", "send");
            if (Guid.TryParse(messageId, out var message)) activity.SetTag("messaging.message.id", message.ToString());
            if (Guid.TryParse(orderId, out var order)) activity.SetTag("order_id", order.ToString());
            if (attempt is int number && number > 0) activity.SetTag("messaging.operation.attempt", number);
            if (activity.Status == ActivityStatusCode.Error) activity.SetTag("error.type", "messaging.publish.failed");
        }
        else if (database)
        {
            activity.SetTag("db.system.name", "postgresql");
            if (databaseOperation is "SELECT" or "INSERT" or "UPDATE" or "DELETE" or "BEGIN" or "COMMIT" or "ROLLBACK")
                activity.SetTag("db.operation.name", databaseOperation);
            activity.DisplayName = "postgresql";
        }
        else if (activity.Kind is ActivityKind.Server or ActivityKind.Client)
        {
            activity.SetTag("http.request.method", method);
            if (status is int code && code is >= 100 and <= 599) activity.SetTag("http.response.status_code", code);
            if (activity.Kind == ActivityKind.Server)
            {
                var route = activity.GetCustomProperty(ServiceTelemetry.RouteProperty) as string ?? "unmatched";
                activity.SetTag("http.route", route);
                activity.DisplayName = method + " " + route;
            }
            else
            {
                if (peer is "mecanica-atendimento" or "mecanica-os" or "mecanica-catalogo-estoque" or "mecanica-pagamento" or "mecanica-compositor" or "mercado-pago" or "aws" or "http-dependency")
                    activity.SetTag("peer.service", peer);
                activity.DisplayName = "HTTP " + method;
            }
        }
        else activity.DisplayName = "operation";
        foreach (ref var item in activity.EnumerateEvents())
            item = new ActivityEvent(item.Name == "exception" ? "exception" : "technical-event", item.Timestamp,
                new ActivityTagsCollection { { "exception.message", ServiceTelemetry.SafeError } });
        foreach (ref var link in activity.EnumerateLinks())
            link = new ActivityLink(new ActivityContext(link.Context.TraceId, link.Context.SpanId, link.Context.TraceFlags, isRemote: link.Context.IsRemote));
        if (activity.Status == ActivityStatusCode.Error) activity.SetStatus(ActivityStatusCode.Error, ServiceTelemetry.SafeError);
    }
}

internal sealed class SafeLogProcessor : BaseProcessor<LogRecord>
{
    public override void OnEnd(LogRecord record)
    {
        record.Attributes = ServiceTelemetry.LogFields(record.Attributes, record.Exception);
        record.Body = ServiceTelemetry.SafeMessage;
        record.FormattedMessage = ServiceTelemetry.SafeMessage;
        record.Exception = null;
        record.TraceState = null;
        record.EventId = new EventId(record.EventId.Id);
    }
}

internal sealed class SafeConsoleProvider(string service, string environment) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Logger(service, environment);
    public void Dispose() { }
    private sealed class Logger(string service, string environment) : ILogger
    {
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Information;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(level)) return;
            var fields = ServiceTelemetry.LogFields(state as IEnumerable<KeyValuePair<string, object?>>, error).ToDictionary();
            fields["service.name"] = service; fields["deployment.environment.name"] = environment;
            fields["event_id"] = id.Id; fields["severity"] = level.ToString(); fields["message"] = ServiceTelemetry.SafeMessage;
            fields["timestamp"] = DateTimeOffset.UtcNow;
            if (Activity.Current is { } activity)
            {
                fields["trace_id"] = activity.TraceId.ToString(); fields["span_id"] = activity.SpanId.ToString();
            }
            Console.WriteLine(JsonSerializer.Serialize(fields));
        }
    }
}
