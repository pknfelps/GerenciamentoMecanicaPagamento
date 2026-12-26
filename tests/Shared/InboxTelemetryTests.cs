using System.Collections.Concurrent;
using System.Diagnostics;
using GerenciamentoMecanica.Observability;

namespace GerenciamentoMecanica.TelemetryTests;

[TestFixture, NonParallelizable]
public sealed class InboxTelemetryTests
{
    private const string Parent = "00-11111111111111111111111111111111-2222222222222222-01";
    private ActivityListener listener = null!;

    [SetUp]
    public void Listen()
    {
        listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == InboxTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
    }

    [TearDown]
    public void StopListening() => listener.Dispose();

    [Test]
    public void IndividualMessageUsesOnlyTheRemoteW3cParent()
    {
        using var ambient = new Activity("unrelated").Start();
        using var activity = InboxTelemetry.Start(Parent, Guid.NewGuid().ToString());
        Assert.That(activity, Is.Not.Null);
        Assert.That(activity!.TraceId.ToHexString(), Is.EqualTo(new string('1', 32)));
        Assert.That(activity.ParentSpanId.ToHexString(), Is.EqualTo(new string('2', 16)));
        Assert.That(activity.HasRemoteParent, Is.True);
        Assert.That(activity.Kind, Is.EqualTo(ActivityKind.Consumer));
        Assert.That(activity.Links, Is.Empty);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("invalid")]
    [TestCase("00-00000000000000000000000000000000-2222222222222222-01")]
    [TestCase("00-11111111111111111111111111111111-0000000000000000-01")]
    [TestCase("00-11111111111111111111111111111111-2222222222222222-01,private")]
    public void MissingOrInvalidContextCreatesANewRootAndRestoresAmbient(string? parent)
    {
        using var ambient = new Activity("unrelated").Start();
        using (var activity = InboxTelemetry.Start(parent, Guid.NewGuid().ToString()))
        {
            Assert.That(activity, Is.Not.Null);
            Assert.That(activity!.TraceId, Is.Not.EqualTo(ambient.TraceId));
            Assert.That(activity.ParentSpanId, Is.EqualTo(default(ActivitySpanId)));
            Assert.That(activity.Links, Is.Empty);
        }
        Assert.That(Activity.Current, Is.SameAs(ambient));
    }

    [Test]
    public void BatchPreservesTheInvocationAndLinksToTheMessage()
    {
        using var invocation = new Activity("lambda").Start();
        invocation.TraceStateString = "private=do-not-export";
        using var activity = InboxTelemetry.Start(Parent, Guid.NewGuid().ToString(), linkParent: true);
        Assert.That(activity!.TraceId, Is.EqualTo(invocation.TraceId));
        Assert.That(activity.ParentSpanId, Is.EqualTo(invocation.SpanId));
        Assert.That(activity.TraceStateString, Is.Null.Or.Empty);
        Assert.That(activity.Links.Single().Context.TraceId.ToHexString(), Is.EqualTo(new string('1', 32)));
        Assert.That(activity.Links.Single().Context.TraceState, Is.Null.Or.Empty);
    }

    [Test]
    public void BatchWithoutInvocationCreatesARootAndLinksTheRemoteContext()
    {
        var previous = Activity.Current;
        Activity.Current = null;
        try
        {
            using var activity = InboxTelemetry.Start(Parent, Guid.NewGuid().ToString(), linkParent: true);
            Assert.That(activity!.TraceId.ToHexString(), Is.Not.EqualTo(new string('1', 32)));
            Assert.That(activity.ParentSpanId, Is.EqualTo(default(ActivitySpanId)));
            Assert.That(activity.Links.Single().Context.TraceId.ToHexString(), Is.EqualTo(new string('1', 32)));
        }
        finally { Activity.Current = previous; }
    }

    [Test]
    public void InvalidBatchContextStartsANewTraceAndLinksTheInvocation()
    {
        using var invocation = new Activity("lambda").Start();
        using var activity = InboxTelemetry.Start("invalid", Guid.NewGuid().ToString(), linkParent: true);
        Assert.That(activity!.TraceId, Is.Not.EqualTo(invocation.TraceId));
        Assert.That(activity.ParentSpanId, Is.EqualTo(default(ActivitySpanId)));
        Assert.That(activity.Links.Single().Context.TraceId, Is.EqualTo(invocation.TraceId));
    }

    [Test]
    public async Task ConcurrentMessagesKeepTheirOwnContexts()
    {
        var ids = new ConcurrentBag<string>();
        async Task Consume(string parent)
        {
            using var activity = InboxTelemetry.Start(parent, Guid.NewGuid().ToString());
            await Task.Yield();
            ids.Add(Activity.Current!.TraceId.ToHexString());
        }
        await Task.WhenAll(Consume(Parent), Consume(Parent.Replace(new string('1', 32), new string('3', 32))));
        Assert.That(ids, Is.EquivalentTo(new[] { new string('1', 32), new string('3', 32) }));
    }

    [Test]
    public void ExportKeepsTechnicalIdsAndRemovesPrivateMetadata()
    {
        var messageId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var sqsId = Guid.NewGuid();
        using var activity = InboxTelemetry.Start(Parent, sqsId.ToString());
        InboxTelemetry.Identify(messageId, orderId);
        activity!.SetTag("email", "private@example.invalid");
        activity.AddBaggage("customer", "private");
        activity.TraceStateString = "private=value";
        activity.AddEvent(new ActivityEvent("private", tags: new ActivityTagsCollection { { "body", "private" } }));
        InboxTelemetry.Finish(activity, "failed");
        Assert.That(MessagingTraceSanitizer.Sanitize(activity), Is.True);
        Assert.That(activity.DisplayName, Is.EqualTo("sqs process"));
        Assert.That(activity.GetTagItem("message_id"), Is.EqualTo(messageId.ToString()));
        Assert.That(activity.GetTagItem("order_id"), Is.EqualTo(orderId.ToString()));
        Assert.That(activity.GetTagItem("messaging.message.id"), Is.EqualTo(sqsId.ToString()));
        Assert.That(activity.GetTagItem("email"), Is.Null);
        Assert.That(activity.Baggage, Is.Empty);
        Assert.That(activity.TraceStateString, Is.Null.Or.Empty);
        Assert.That(activity.Events.Single().Name, Is.EqualTo("technical-event"));
        Assert.That(activity.Events.Single().Tags, Is.Empty);
        Assert.That(activity.StatusDescription, Does.Not.Contain("private"));
    }
}
