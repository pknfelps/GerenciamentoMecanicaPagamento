using Amazon.SQS.Model;
using GerenciamentoMecanica.Observability;
using GerenciamentoMecanica.SignalTesting;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed partial class DynamoDbOutboxTests
{
    [Test]
    public async Task TransientPublicationFailureIsObservedAsRecoveredOnlyAfterTheConfirmedWrite()
    {
        await SeedAsync();
        using var signals = new SignalRecording();
        using var sqs = new ControlledSqs();
        var publisher = Publisher(sqs);
        Assert.That(await publisher.PublishNextAsync(default), Is.True);
        clock.Now = clock.Now.AddSeconds(1);
        sqs.Send = _ => Task.FromResult(new SendMessageResponse { MessageId = "confirmed" });
        Assert.That(await publisher.PublishNextAsync(default), Is.True);
        Assert.That(await publisher.PublishNextAsync(default), Is.False);
        Assert.That(signals.Count(OperationSignals.Events, "outbox.publish", "retry_scheduled"), Is.EqualTo(1));
        Assert.That(signals.Count(OperationSignals.Events, "outbox.publish", "recovered"), Is.EqualTo(1));
        Assert.That(signals.Count(OperationSignals.TerminalFailures, "outbox.publish"), Is.Zero);
        signals.Evidence("outbox-transient-recovered");
    }
}
