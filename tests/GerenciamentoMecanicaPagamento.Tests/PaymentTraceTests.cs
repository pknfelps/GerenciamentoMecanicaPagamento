using System.Diagnostics;
using Amazon.SQS.Model;
using GerenciamentoMecanica.Observability;
using GerenciamentoMecanica.OutboxTesting;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed partial class DynamoDbOutboxTests
{
    [Test]
    public async Task OriginalTraceSurvivesFiveFailuresAndResumeWithDistinctProducerSpans()
    {
        string original;
        Guid id;
        using (var creation = new Activity("original-event").SetIdFormat(ActivityIdFormat.W3C).Start())
        {
            creation.TraceStateString = "private=DO_NOT_PROPAGATE";
            creation.AddBaggage("private", "DO_NOT_PROPAGATE");
            id = await SeedAsync();
            original = (await ReadAsync())["trace_parent"].S;
            Assert.That(original, Is.EqualTo(creation.Id));
        }
        var parent = OutboxTelemetry.Read(original);
        using var recorder = new AttemptRecording();
        using var sqs = new ControlledSqs();
        using var worker = new Activity("unrelated-worker").SetIdFormat(ActivityIdFormat.W3C).Start();
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            Assert.That(await Publisher(sqs).PublishNextAsync(default), Is.True);
            Assert.That((await ReadAsync())["trace_parent"].S, Is.EqualTo(original));
            if (attempt < 5) clock.Now = clock.Now.AddSeconds(1 << (attempt - 1));
        }
        Assert.That(await store.ResumeAsync(id, default), Is.True);
        sqs.Send = _ => Task.FromResult(new SendMessageResponse { MessageId = "acknowledged" });
        Assert.That(await Publisher(sqs).PublishNextAsync(default), Is.True);
        Assert.That((await ReadAsync())["trace_parent"].S, Is.EqualTo(original));
        Assert.That(sqs.TraceParents, Has.Count.EqualTo(6).And.All.EqualTo(original));
        Assert.That(sqs.Bodies, Has.Count.EqualTo(6).And.All.EqualTo(sqs.Bodies[0]));
        Assert.That(sqs.Bodies[0], Does.Not.Contain("traceparent").And.Not.Contain("trace_parent").And.Not.Contain("baggage"));
        Assert.That(recorder.Spans, Has.Count.EqualTo(6));
        Assert.That(recorder.Spans.Select(span => span.SpanId).Distinct().Count(), Is.EqualTo(6));
        Assert.That(recorder.Spans.Select(span => span.TraceId), Is.All.EqualTo(parent.TraceId.ToHexString()));
        Assert.That(recorder.Spans.Select(span => span.ParentSpanId), Is.All.EqualTo(parent.SpanId.ToHexString()));
        Assert.That(recorder.Spans.Take(5).Select(span => span.Status), Is.All.EqualTo(ActivityStatusCode.Error.ToString()));
        Assert.That(recorder.Spans.Last().Status, Is.EqualTo(ActivityStatusCode.Ok.ToString()));
        Assert.That(recorder.Spans.Select(span => span.Tags["messaging.operation.attempt"]), Is.EqualTo(new object[] { 1, 2, 3, 4, 5, 1 }));
        TraceEvidence.Write("retry-resume", new { message_id = id, traceparent = original, attempts = recorder.Spans });
    }
}
