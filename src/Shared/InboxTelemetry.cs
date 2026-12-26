using System.Diagnostics;

namespace GerenciamentoMecanica.Observability;

internal static class InboxTelemetry
{
    internal const string SourceName = MessagingTraceSanitizer.SourceName;
    private static readonly ActivitySource Source = new(SourceName);

    internal static Activity? Start(string? traceParent, string? sqsMessageId, bool linkParent = false)
    {
        var remote = Parse(traceParent);
        var invocation = Activity.Current?.IdFormat == ActivityIdFormat.W3C ? Clean(Activity.Current.Context) : default;
        Activity? activity;
        if (remote != default && !linkParent)
            activity = Source.CreateActivity("sqs process", ActivityKind.Consumer, remote, idFormat: ActivityIdFormat.W3C);
        else
        {
            ActivityLink[] links = remote != default ? [new(remote)] :
                linkParent && invocation != default ? [new(invocation)] : [];
            activity = remote != default && invocation != default && linkParent
                ? Source.CreateActivity("sqs process", ActivityKind.Consumer, invocation, links: links, idFormat: ActivityIdFormat.W3C)
                : Source.CreateActivity("sqs process", ActivityKind.Consumer, parentId: "", links: links, idFormat: ActivityIdFormat.W3C);
        }
        activity?.Start();
        activity?.SetTag("messaging.system", "aws_sqs");
        activity?.SetTag("messaging.operation.name", "process");
        if (Guid.TryParseExact(sqsMessageId, "D", out var id) && id != Guid.Empty)
            activity?.SetTag("messaging.message.id", id.ToString());
        return activity;
    }

    private static ActivityContext Parse(string? value)
    {
        if (value is not { Length: 55 } || !value.StartsWith("00-", StringComparison.Ordinal) ||
            !ActivityContext.TryParse(value, null, isRemote: true, out var context) ||
            value != $"00-{context.TraceId.ToHexString()}-{context.SpanId.ToHexString()}-{(byte)context.TraceFlags:x2}")
            return default;
        return Clean(context);
    }

    private static ActivityContext Clean(ActivityContext context) =>
        new(context.TraceId, context.SpanId, context.TraceFlags, isRemote: context.IsRemote);

    internal static void Identify(Guid messageId, Guid orderId)
    {
        if (Activity.Current is { Source.Name: SourceName, Kind: ActivityKind.Consumer } activity)
        {
            if (messageId != Guid.Empty) activity.SetTag("message_id", messageId.ToString());
            if (orderId != Guid.Empty) activity.SetTag("order_id", orderId.ToString());
        }
    }

    internal static void Finish(Activity? activity, string outcome)
    {
        activity?.SetTag("messaging.operation.outcome", outcome);
        if (outcome == "failed")
            activity?.SetStatus(ActivityStatusCode.Error, "Falha tecnica no processamento SQS.");
        else if (outcome == "acknowledged")
            activity?.SetStatus(ActivityStatusCode.Ok);
    }

}
