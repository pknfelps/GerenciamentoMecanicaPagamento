using System.Diagnostics;

namespace GerenciamentoMecanica.Observability;

internal static class MessagingTraceSanitizer
{
    internal const string SourceName = "Mecanica.Inbox";
    internal static bool Sanitize(Activity activity)
    {
        if (activity.Source.Name != SourceName || activity.Kind != ActivityKind.Consumer) return false;
        var identifiers = new Dictionary<string, Guid>();
        foreach (var key in new[] { "messaging.message.id", "message_id", "order_id" })
            if (activity.GetTagItem(key) is string value && Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty)
                identifiers[key] = id;
        var outcome = activity.GetTagItem("messaging.operation.outcome") as string;
        foreach (var tag in activity.TagObjects.ToArray()) activity.SetTag(tag.Key, null);
        foreach (var item in activity.Baggage.ToArray()) activity.SetBaggage(item.Key, null);
        activity.TraceStateString = null;
        activity.DisplayName = "sqs process";
        activity.SetTag("messaging.system", "aws_sqs");
        activity.SetTag("messaging.operation.name", "process");
        foreach (var item in identifiers) activity.SetTag(item.Key, item.Value.ToString());
        if (outcome is "acknowledged" or "retry" or "failed" or "cancelled")
            activity.SetTag("messaging.operation.outcome", outcome);
        foreach (ref var link in activity.EnumerateLinks()) link = new ActivityLink(new ActivityContext(link.Context.TraceId, link.Context.SpanId, link.Context.TraceFlags, isRemote: link.Context.IsRemote));
        foreach (ref var item in activity.EnumerateEvents())
            item = new ActivityEvent("technical-event", item.Timestamp);
        if (activity.Status == ActivityStatusCode.Error)
        {
            activity.SetTag("error.type", "messaging.process.failed");
            activity.SetStatus(ActivityStatusCode.Error, "Falha tecnica no processamento SQS.");
        }
        return true;
    }
}
