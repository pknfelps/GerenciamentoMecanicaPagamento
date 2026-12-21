using System.Diagnostics;

namespace GerenciamentoMecanica.Observability;

internal static class OutboxTelemetry
{
    internal const string SourceName = "Mecanica.Outbox";
    private static readonly ActivitySource Source = new(SourceName);

    // Store only W3C IDs/flags, never baggage, tracestate or request metadata.
    internal static string Capture()
    {
        var current = Activity.Current;
        var context = current?.IdFormat == ActivityIdFormat.W3C ? current.Context : default;
        if (context.TraceId == default || context.SpanId == default)
            context = new(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
        return Format(context);
    }

    internal static ActivityContext Read(string? traceParent)
    {
        if (traceParent is null || traceParent.Length != 55 || !traceParent.StartsWith("00-", StringComparison.Ordinal) ||
            !ActivityContext.TryParse(traceParent, null, isRemote: true, out var context) || Format(context) != traceParent)
            throw new InvalidOperationException("Contexto W3C persistido na outbox invalido.");
        return context;
    }

    internal static string Format(ActivityContext context) =>
        $"00-{context.TraceId.ToHexString()}-{context.SpanId.ToHexString()}-{(byte)context.TraceFlags:x2}";

    internal static Activity? StartAttempt(string traceParent, Guid messageId, Guid? orderId, int attempt)
    {
        // The explicit parent prevents a worker's ambient activity replacing the event context.
        var activity = Source.StartActivity("sqs publish", ActivityKind.Producer, Read(traceParent));
        activity?.SetTag("messaging.system", "aws_sqs");
        activity?.SetTag("messaging.operation.name", "send");
        activity?.SetTag("messaging.message.id", messageId.ToString());
        activity?.SetTag("messaging.operation.attempt", attempt);
        if (orderId is { } id) activity?.SetTag("order_id", id.ToString());
        return activity;
    }

    internal static void Finish(Activity? activity, bool accepted)
    {
        if (accepted) activity?.SetStatus(ActivityStatusCode.Ok);
        else
        {
            activity?.SetTag("error.type", "messaging.publish.failed");
            activity?.SetStatus(ActivityStatusCode.Error, "Falha tecnica na publicacao SQS.");
        }
    }
}
