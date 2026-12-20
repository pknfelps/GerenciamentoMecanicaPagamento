using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace GerenciamentoMecanica.Observability;

// Versioned with the other Shared adapters. Case identifiers belong only in logs/traces.
internal static class OperationSignals
{
    internal const string MeterName = "Mecanica.Operations";
    internal const string Events = "mecanica.operations.events";
    internal const string TechnicalFailures = "mecanica.operations.technical_failures";
    internal const string TerminalFailures = "mecanica.operations.terminal_failures";
    private static readonly Meter Meter = new(MeterName);
    private static readonly ActivitySource Source = new(MeterName);
    private static readonly Counter<long> EventsCounter = Meter.CreateCounter<long>(Events, "{event}");
    private static readonly Counter<long> TechnicalCounter = Meter.CreateCounter<long>(TechnicalFailures, "{failure}");
    private static readonly Counter<long> TerminalCounter = Meter.CreateCounter<long>(TerminalFailures, "{failure}");
    internal static bool Operation(string? value) => value is "outbox.publish" or "webhook.process"
        or "quote.compensate" or "reservation.compensate" or "reservation.consume" or "order.transition"
        or "order.request" or "reservation.request" or "email.send" or "email.prepare"
        or "mercado_pago.create" or "mercado_pago.read" or "mercado_pago.cancel" or "mercado_pago.refund";
    internal static bool Outcome(string? value) => value is "succeeded" or "recovered" or "retry_scheduled"
        or "failed" or "lease_lost" or "technical_failure" or "compensated" or "compensation_requested"
        or "business_rejected" or "resumed";
    internal static bool State(string? value) => value is "none" or "PENDING" or "PUBLISHED" or "FAILED" or "PROCESSED";

    // Only documented provider-key shapes, never arbitrary request IDs or header values.
    internal static bool NotificationKey(string? value)
    {
        if (value is not { Length: > 0 and <= 320 }) return false;
        static bool Digits(string text) => text.Length is > 0 and <= 64 && text.All(char.IsAsciiDigit);
        var parts = value.Split(':');
        if (parts is ["mercado-pago", "event", var id]) return Digits(id);
        return parts is ["mercado-pago", "order", var resource, var action, var version] &&
            resource.Length is > 3 and <= 128 && resource.StartsWith("ORD", StringComparison.Ordinal) && resource.All(char.IsAsciiLetterOrDigit) &&
            action is "order.created" or "order.updated" or "order.processed" or "order.canceled" or "order.expired" or "order.failed" && Digits(version);
    }

    internal readonly record struct Correlation(Guid? OrderId = null, Guid? MessageId = null,
        Guid? OperationId = null, int? QuoteVersion = null, Guid? ChargeId = null, string? ProviderNotificationKey = null);

    internal static void Record(string operation, string outcome, string state = "none", int attempt = 0,
        Correlation correlation = default, ILogger? logger = null)
    {
        // Observation must never roll back a committed effect or alter the retry contract.
        try
        {
            if (!Operation(operation) || !Outcome(outcome) || !State(state)) return;
            var technical = outcome is "failed" or "technical_failure" or "retry_scheduled";
            var tags = new TagList { { "operation", operation }, { "outcome", outcome }, { "operational_state", state } };
            EventsCounter.Add(1, tags);
            if (technical) TechnicalCounter.Add(1, tags);
            if (state == "FAILED" && operation is "outbox.publish" or "webhook.process") TerminalCounter.Add(1, tags);
            using var activity = Source.StartActivity("operation result", ActivityKind.Internal);
            correlation = correlation with { ProviderNotificationKey = NotificationKey(correlation.ProviderNotificationKey) ? correlation.ProviderNotificationKey : null };
            RecordTrace(activity, operation, outcome, state, attempt, correlation, technical);
            RecordLog(logger, operation, outcome, state, attempt, correlation, technical);
        }
        catch (Exception) { /* Telemetry is best effort; persistence remains authoritative. */ }
    }

    private static void RecordTrace(Activity? activity, string operation, string outcome, string state, int attempt,
        Correlation correlation, bool technical)
    {
        if (activity is null) return;

        activity.SetTag("operation", operation);
        activity.SetTag("outcome", outcome);
        activity.SetTag("operational_state", state);
        if (correlation.ProviderNotificationKey is not null) activity.SetTag("notification_key", correlation.ProviderNotificationKey);
        if (attempt > 0) activity.SetTag("attempt", attempt);
        if (correlation.OrderId is { } order) activity.SetTag("order_id", order.ToString());
        if (correlation.MessageId is { } message) activity.SetTag("message_id", message.ToString());
        if (correlation.OperationId is { } operationId) activity.SetTag("operation_id", operationId.ToString());
        if (correlation.QuoteVersion is > 0) activity.SetTag("quote_version", correlation.QuoteVersion);
        if (correlation.ChargeId is { } charge) activity.SetTag("charge_id", charge.ToString());
        activity.SetStatus(technical ? ActivityStatusCode.Error : ActivityStatusCode.Ok,
            technical ? "Falha tecnica na operacao." : null);
    }

    private static void RecordLog(ILogger? logger, string operation, string outcome, string state, int attempt,
        Correlation correlation, bool technical)
    {
        var level = technical ? LogLevel.Warning : LogLevel.Information;
        if (logger?.IsEnabled(level) != true) return;
        logger.Log(level, new EventId(2070),
            "Operação {Operation}: {Outcome}, estado {OperationalState}, tentativa {Attempt}. OS {OrderId}, mensagem {MessageId}, operação {OperationId}, versão {QuoteVersion}, cobrança {ChargeId}, notificação {NotificationKey}.",
            operation, outcome, state, attempt, correlation.OrderId, correlation.MessageId,
            correlation.OperationId, correlation.QuoteVersion, correlation.ChargeId, correlation.ProviderNotificationKey);
    }

    internal static void Outbox(string state, int attempt, Guid? orderId, Guid messageId, ILogger? logger = null) =>
        Record("outbox.publish", state switch
        {
            "FAILED" => "failed", "PENDING" => "retry_scheduled",
            "PUBLISHED" when attempt > 1 => "recovered", "PUBLISHED" => "succeeded", _ => "lease_lost"
        }, State(state) ? state : "none", attempt, new(orderId, messageId), logger);
}
