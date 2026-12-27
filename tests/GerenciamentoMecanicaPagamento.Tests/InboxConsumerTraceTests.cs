using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using GerenciamentoMecanica.Observability;
using GerenciamentoMecanicaPagamento.Infrastructure.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;

namespace GerenciamentoMecanica.TelemetryTests;

[TestFixture, NonParallelizable]
public sealed class InboxConsumerTraceTests
{
    private const string Parent = "00-11111111111111111111111111111111-2222222222222222-01";

    [TestCase(true, false, "acknowledged", 1)]
    [TestCase(false, false, "retry", 0)]
    [TestCase(true, true, "failed", 1)]
    public async Task PollUsesTheReceivedParentAndPreservesTheAcknowledgementContract(bool accepted, bool ackFails, string outcome, int deletes)
    {
        Activity? span = null;
        using var listener = Listen(activity => span = activity);
        var messageId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var handler = new Handler(messageId, orderId, accepted);
        await using var services = new ServiceCollection().AddScoped<IInboxHandler>(_ => handler).BuildServiceProvider();
        using var transport = new Transport(Parent, ackFails);
        using var consumer = new SqsInbox(transport, new("local"), services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SqsInbox>.Instance);
        Assert.That(await consumer.PollOnceAsync("local-url", 0, default), Is.True);
        Assert.That(transport.Request!.MessageAttributeNames, Is.EqualTo(new[] { "traceparent" }));
        Assert.That(transport.Deletes, Is.EqualTo(deletes));
        Assert.That(span, Is.Not.Null);
        Assert.That(span!.TraceId.ToHexString(), Is.EqualTo(new string('1', 32)));
        Assert.That(span.ParentSpanId.ToHexString(), Is.EqualTo(new string('2', 16)));
        Assert.That(span.GetTagItem("message_id"), Is.EqualTo(messageId.ToString()));
        Assert.That(span.GetTagItem("order_id"), Is.EqualTo(orderId.ToString()));
        Assert.That(span.GetTagItem("messaging.operation.outcome"), Is.EqualTo(outcome));
    }

    [TestCase(null, "String")]
    [TestCase("invalid", "String")]
    [TestCase(Parent, "Number")]
    public async Task AbsentOrInvalidTraceDoesNotBlockProcessingOrUseThePollingContext(string? parent, string dataType)
    {
        Activity? span = null;
        using var listener = Listen(activity => span = activity);
        using var polling = new Activity("polling").Start();
        await using var services = new ServiceCollection().AddScoped<IInboxHandler>(_ => new Handler(Guid.NewGuid(), Guid.NewGuid(), true)).BuildServiceProvider();
        using var transport = new Transport(parent, false, dataType);
        using var consumer = new SqsInbox(transport, new("local"), services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SqsInbox>.Instance);
        Assert.That(await consumer.PollOnceAsync("local-url", 0, default), Is.True);
        Assert.That(transport.Deletes, Is.EqualTo(1));
        Assert.That(span!.TraceId, Is.Not.EqualTo(polling.TraceId));
        Assert.That(span.ParentSpanId, Is.EqualTo(default(ActivitySpanId)));
        Assert.That(Activity.Current, Is.SameAs(polling));
    }

    private static ActivityListener Listen(Action<Activity> stopped)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == InboxTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = stopped
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private sealed class Handler(Guid messageId, Guid orderId, bool accepted) : IInboxHandler
    {
        public Task<bool> HandleAsync(string body, CancellationToken cancellationToken)
        {
            InboxTelemetry.Identify(messageId, orderId);
            return Task.FromResult(accepted);
        }
    }

    private sealed class Transport(string? parent, bool ackFails, string dataType = "String") : AmazonSQSClient(
        new AnonymousAWSCredentials(), new AmazonSQSConfig { ServiceURL = "http://127.0.0.1:1" })
    {
        internal ReceiveMessageRequest? Request { get; private set; }
        internal int Deletes { get; private set; }
        public override Task<ReceiveMessageResponse> ReceiveMessageAsync(ReceiveMessageRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            var message = new Message { MessageId = Guid.NewGuid().ToString(), Body = "local-envelope", ReceiptHandle = "local-receipt" };
            if (parent is not null) message.MessageAttributes = new() { ["traceparent"] = new() { DataType = dataType, StringValue = parent } };
            return Task.FromResult(new ReceiveMessageResponse { Messages = [message] });
        }
        public override Task<DeleteMessageResponse> DeleteMessageAsync(DeleteMessageRequest request, CancellationToken cancellationToken = default)
        {
            Deletes++;
            return ackFails ? Task.FromException<DeleteMessageResponse>(new IOException("private transport failure"))
                : Task.FromResult(new DeleteMessageResponse());
        }
    }
}
