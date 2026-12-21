using System.Diagnostics;
using GerenciamentoMecanica.Observability;
using GerenciamentoMecanica.SignalTesting;

namespace GerenciamentoMecanica.SignalTests;

[NonParallelizable]
public sealed class OperationSignalContractTests
{
    [Test]
    public void CustomerRefusalIsSuccessfulBusinessObservationAndNeverATechnicalFailure()
    {
        using var recording = new SignalRecording();
        var order = Guid.NewGuid();
        OperationSignals.Record("order.transition", "business_rejected", correlation: new(OrderId: order));
        Assert.That(recording.Count(OperationSignals.Events, "order.transition", "business_rejected"), Is.EqualTo(1));
        Assert.That(recording.Count(OperationSignals.TechnicalFailures, "order.transition"), Is.Zero);
        Assert.That(recording.Spans.Single().Status, Is.EqualTo(ActivityStatusCode.Ok));
        Assert.That(recording.Spans.Single().GetTagItem("order_id"), Is.EqualTo(order.ToString()));
        Assert.That(recording.Samples.All(s => s.Tags.Keys.Order().SequenceEqual(new[] { "operation", "operational_state", "outcome" })), Is.True);
        recording.Evidence("business-refusal");
    }

    [Test]
    public void ExportSanitizerPreservesOperationalCorrelationButRejectsPrivateAndUnboundedFields()
    {
        using var recording = new SignalRecording();
        var order = Guid.NewGuid(); var message = Guid.NewGuid(); var operation = Guid.NewGuid(); var charge = Guid.NewGuid();
        OperationSignals.Record("webhook.process", "failed", "FAILED", 5, new(order, message, operation, 2, charge));
        var activity = recording.Spans.Single();
        activity.SetTag("private", "SECRET"); activity.AddBaggage("email", "SECRET");
        activity.TraceStateString = "private=SECRET";
        new SafeTraceProcessor().OnEnd(activity);
        Assert.That(activity.GetTagItem("order_id"), Is.EqualTo(order.ToString()));
        Assert.That(activity.GetTagItem("message_id"), Is.EqualTo(message.ToString()));
        Assert.That(activity.GetTagItem("operation_id"), Is.EqualTo(operation.ToString()));
        Assert.That(activity.GetTagItem("charge_id"), Is.EqualTo(charge.ToString()));
        Assert.That(activity.GetTagItem("attempt"), Is.EqualTo(5));
        Assert.That(activity.GetTagItem("operational_state"), Is.EqualTo("FAILED"));
        Assert.That(activity.TagObjects.Any(t => Equals(t.Value, "SECRET")), Is.False);
        Assert.That(activity.Baggage, Is.Empty); Assert.That(activity.TraceStateString, Is.Null);
        var unsafeFields = ServiceTelemetry.LogFields([new("operation", "SECRET"), new("outcome", "SECRET"), new("operational_state", "SECRET"), new("attempt", "SECRET"), new("payload", "SECRET")], null);
        Assert.That(unsafeFields, Is.Empty);
        Assert.That(recording.Count(OperationSignals.TerminalFailures, "webhook.process"), Is.EqualTo(1));
        recording.Evidence("sanitized-terminal-contract");
    }
}
