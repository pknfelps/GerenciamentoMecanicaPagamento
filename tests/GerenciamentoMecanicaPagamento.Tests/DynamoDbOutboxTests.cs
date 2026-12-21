using GerenciamentoMecanica.Observability;
using GerenciamentoMecanica.OutboxTesting;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;
using Amazon.SQS;
using Amazon.SQS.Model;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;
using GerenciamentoMecanicaPagamento.Infrastructure.Messaging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using static GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb.DynamoDbAttributes;

using GerenciamentoMecanica.SignalTesting;
namespace GerenciamentoMecanicaPagamento.Tests;

[NonParallelizable]
public sealed partial class DynamoDbOutboxTests : DynamoDbLocalTests
{
    private readonly TestClock clock = new();
    private DynamoDbOutboxStore store = null!;
    private string? eventKey;

    [SetUp]
    public void Setup()
    {
        clock.Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        store = new(Client, EventsTable, clock);
    }

    [TearDown]
    public async Task ClearEventAsync()
    {
        if (eventKey is null)
            return;

        await Client.DeleteItemAsync(EventsTable, IntegrationEventDocument.Key(eventKey));
        eventKey = null;
    }

    [Test]
    public async Task StopsAfterFiveUnconfirmedSendsAndResumesTheSameRecord()
    {
        using var signals = new SignalRecording();
        var id = await SeedAsync();
        using var sqs = new ControlledSqs();
        var publisher = Publisher(sqs);
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            Assert.That(await publisher.PublishNextAsync(default), Is.True);
            var row = await ReadAsync();
            Assert.That((row["status"].S, ReadInteger(row["attempt_count"]), row["last_error_code"].S),
                Is.EqualTo((attempt == 5 ? "FAILED" : "PENDING", attempt, "SqsSemConfirmacao")));
            Assert.That(row.ContainsKey("published_at"), Is.False);
            Assert.That(await publisher.PublishNextAsync(default), Is.False);
            if (attempt < 5)
            {
                var seconds = 1 << (attempt - 1);
                Assert.That(ReadTimestamp(row["outbox_position"]), Is.EqualTo(clock.Now.AddSeconds(seconds)));
                clock.Now = clock.Now.AddSeconds(seconds);
            }
        }

        Assert.That(signals.Count(OperationSignals.TerminalFailures, "outbox.publish"), Is.EqualTo(1));
        Assert.That(signals.Count(OperationSignals.Events, "outbox.publish", "retry_scheduled"), Is.EqualTo(4));
        signals.Evidence("outbox-exhausted-once");
        Assert.That(await store.ResumeAsync(Guid.NewGuid(), default), Is.False);
        Assert.That(await store.ResumeAsync(id, default), Is.True);
        Assert.That(await store.ResumeAsync(id, default), Is.False);
        var resumed = await ReadAsync();
        Assert.That((resumed["status"].S, resumed["attempt_count"].N, ReadId(resumed["message_id"])),
            Is.EqualTo(("PENDING", "0", id)));
        sqs.Send = _ => Task.FromResult(new SendMessageResponse { MessageId = "sqs-acknowledged" });
        Assert.That(await publisher.PublishNextAsync(default), Is.True);
        await VerifyPublishedAsync(id, attempts: 1);
        Assert.That(sqs.Bodies, Has.Count.EqualTo(6).And.All.EqualTo(sqs.Bodies[0]));
        Assert.That(ReadMessageId(sqs.Bodies[0]), Is.EqualTo(id));
    }

    [Test]
    public async Task TheIndexExcludesProviderNotificationsAndTwoWorkersCannotOwnTheSameSend()
    {
        var notificationKey = "provider#outbox-test#" + Guid.NewGuid();
        await new DynamoDbIntegrationEventStore(Client, EventsTable, clock)
            .RegisterAsync(new ProviderNotification(notificationKey, "TEST", null, "payment", "example", "created"));
        Assert.That(await store.TryAcquireNextAsync(default), Is.Null);
        var id = await SeedAsync();
        using var sqs = new ControlledSqs();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledgement = new TaskCompletionSource<SendMessageResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        sqs.Send = async token =>
        {
            started.SetResult();
            return await acknowledgement.Task.WaitAsync(token);
        };

        var first = Publisher(sqs).PublishNextAsync(default);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That((await ReadAsync())["status"].S, Is.EqualTo("PROCESSING"));
            Assert.That(await Publisher(sqs).PublishNextAsync(default), Is.False);
            Assert.That(sqs.Bodies, Has.Count.EqualTo(1));
        }
        finally
        {
            acknowledgement.TrySetResult(new SendMessageResponse { MessageId = "sqs-acknowledged" });
            await first;
        }

        await VerifyPublishedAsync(id, attempts: 1);
        var notification = await Client.GetItemAsync(EventsTable, IntegrationEventDocument.Key(notificationKey), true);
        Assert.That(notification.Item["status"].S, Is.EqualTo("PENDING"));
    }

    [Test]
    public async Task AnInterruptedAttemptCanBeReacquiredAndTheExpiredLastAttemptBecomesRecoverable()
    {
        using var signals = new SignalRecording();
        var id = await SeedAsync();
        var originalParent = (await ReadAsync())["trace_parent"].S;
        var first = await store.TryAcquireNextAsync(default);
        Assert.That(first!.TraceParent, Is.EqualTo(originalParent));
        Assert.That(first, Is.Not.Null);
        Assert.That(await store.TryAcquireNextAsync(default), Is.Null);
        for (var attempt = 2; attempt <= 5; attempt++)
        {
            clock.Now = clock.Now.AddSeconds(30);
            var retry = await store.TryAcquireNextAsync(default);
            Assert.That(retry, Is.Not.Null);
            Assert.That((retry!.MessageId, retry.Attempt), Is.EqualTo((id, attempt)));
            Assert.That(retry.TraceParent, Is.EqualTo(originalParent));
            Assert.That(retry.Token, Is.Not.EqualTo(first!.Token));
            Assert.That(await store.FinishAsync(first, null, default), Is.False);
        }

        clock.Now = clock.Now.AddSeconds(30);
        Assert.That(await store.TryAcquireNextAsync(default), Is.Null);
        var failed = await ReadAsync();
        Assert.That((failed["status"].S, failed["last_error_code"].S),
            Is.EqualTo(("FAILED", "PrazoDaUltimaTentativaExpirado")));
        Assert.That(await store.TryAcquireNextAsync(default), Is.Null);
        Assert.That(signals.Count(OperationSignals.TerminalFailures, "outbox.publish"), Is.EqualTo(1));
        signals.Evidence("outbox-expired-fifth-lease");
        Assert.That(await store.ResumeAsync(id, default), Is.True);
    }

    [TestCase("OS", "QuoteIssued")]
    [TestCase("OS", "PaymentConfirmed")]
    [TestCase("CATALOG_STOCK", "QuoteRejected")]
    [Category("AwsEmulator")]
    public async Task TheLocalTransportRecoversFromAMissingQueueAndSendsTheOriginalMessage(string consumer, string type)
    {
        var manifest = Environment.GetEnvironmentVariable("SAGA_SQS_TEST_MANIFEST");
        if (string.IsNullOrWhiteSpace(manifest))
            Assert.Ignore("Defina SAGA_SQS_TEST_MANIFEST com o perfil local da Saga.");

        var id = await SeedAsync(consumer, type);
        var originalParent = (await ReadAsync())["trace_parent"].S;
        using var data = JsonDocument.Parse(await File.ReadAllTextAsync(manifest!));
        var profile = data.RootElement;
        var endpoint = new Uri(profile.GetProperty("endpoint").GetString()!);
        Assert.That(endpoint.GetLeftPart(UriPartial.Authority), Is.EqualTo("https://127.0.0.1:9297"));
        var credentials = new CredentialProfileStoreChain(profile.GetProperty("credentials_file").GetString());
        Assert.That(credentials.TryGetAWSCredentials("default", out var localCredentials), Is.True);
        using var ca = X509CertificateLoader.LoadCertificateFromFile(profile.GetProperty("ca_bundle").GetString()!);
        using var sqs = new AmazonSQSClient(localCredentials, new AmazonSQSConfig
        {
            ServiceURL = endpoint.AbsoluteUri,
            AuthenticationRegion = profile.GetProperty("region").GetString(),
            MaxErrorRetry = 0,
            HttpClientFactory = new LoopbackCertificateFactory(ca)
        });
        var queue = new Uri(profile.GetProperty("routes").GetProperty(type).GetString()!);
        Assert.That(queue.GetLeftPart(UriPartial.Authority), Is.EqualTo(endpoint.GetLeftPart(UriPartial.Authority)));
        Assert.That(queue.AbsolutePath, Does.StartWith("/000000000000/"));

        var missing = "mecanica-local-missing-" + Guid.NewGuid().ToString("N");
        Assert.That(await Publisher(sqs, consumer, missing).PublishNextAsync(default), Is.True);
        var afterFailure = await ReadAsync();
        Assert.Multiple(() =>
        {
            Assert.That(afterFailure["status"].S, Is.EqualTo("PENDING"));
            Assert.That(afterFailure["attempt_count"].N, Is.EqualTo("1"));
            Assert.That(afterFailure["message"].M["message_id"].S, Is.EqualTo(id.ToString("D")));
            Assert.That(afterFailure.ContainsKey("published_at"), Is.False);
        });

        clock.Now = clock.Now.AddSeconds(1);
        Assert.That(await Publisher(sqs, consumer, queue.Segments[^1]).PublishNextAsync(default), Is.True);
        await VerifyPublishedAsync(id, attempts: 2);
        var delivered = await sqs.ReceiveMessageAsync(new ReceiveMessageRequest
        {
            QueueUrl = queue.AbsoluteUri, MaxNumberOfMessages = 1, WaitTimeSeconds = 2, MessageAttributeNames = ["All"]
        });
        var message = delivered.Messages.Single();
        Assert.That(message.MessageAttributes.Keys, Is.EquivalentTo(new[] { "traceparent" }));
        Assert.That(message.MessageAttributes["traceparent"].DataType, Is.EqualTo("String"));
        Assert.That(message.MessageAttributes["traceparent"].StringValue, Is.EqualTo(originalParent));
        Assert.That(afterFailure["trace_parent"].S, Is.EqualTo(originalParent));
        TraceEvidence.Write("sqs-" + type, new { kind = "observed-local-sqs-receive", message_type = type, message_id = id,
            traceparent = message.MessageAttributes["traceparent"].StringValue, data_type = message.MessageAttributes["traceparent"].DataType,
            failed_attempt_preserved_context = afterFailure["trace_parent"].S == originalParent, attempts = 2 });
        using var body = JsonDocument.Parse(message.Body);
        Assert.Multiple(() =>
        {
            Assert.That(body.RootElement.GetProperty("message_id").GetGuid(), Is.EqualTo(id));
            Assert.That(body.RootElement.GetProperty("message_type").GetString(), Is.EqualTo(type));
            Assert.That(body.RootElement.GetProperty("schema_version").GetInt32(), Is.EqualTo(1));
            Assert.That(body.RootElement.GetProperty("quote_version").GetInt32(), Is.EqualTo(2));
        });
        await sqs.DeleteMessageAsync(queue.AbsoluteUri, message.ReceiptHandle);
    }

    private async Task<Guid> SeedAsync(string destination = "OS", string type = "QuoteIssued")
    {
        var order = Guid.NewGuid();
        eventKey = $"outbox#quote#{order:D}#2#test";
        var envelope = new Dictionary<string, AttributeValue>
        {
            ["message_type"] = Text(type), ["order_id"] = Id(order),
            ["schema_version"] = Number(1), ["quote_version"] = Number(2)
        };
        if (type == "QuoteIssued")
        {
            envelope["operation_id"] = Id(Guid.NewGuid());
            envelope["issued_at"] = Timestamp(clock.Now);
        }
        else if (type == "PaymentConfirmed")
        {
            envelope["charge_id"] = Id(Guid.NewGuid());
            envelope["confirmed_at"] = Timestamp(clock.Now);
        }
        else
        {
            envelope["lock_operation_id"] = Id(Guid.NewGuid());
            envelope["decided_at"] = Timestamp(clock.Now);
        }

        var write = DynamoDbOutbox.Pending(EventsTable, eventKey, destination, clock.Now, envelope);
        await Client.TransactWriteItemsAsync(new TransactWriteItemsRequest { TransactItems = [write] });
        return ReadId(envelope["message_id"]);
    }

    private async Task<Dictionary<string, AttributeValue>> ReadAsync() =>
        (await Client.GetItemAsync(EventsTable, IntegrationEventDocument.Key(eventKey!), true)).Item;

    private async Task VerifyPublishedAsync(Guid id, int attempts)
    {
        var row = await ReadAsync();
        Assert.Multiple(() =>
        {
            Assert.That(row["status"].S, Is.EqualTo("PUBLISHED"));
            Assert.That(ReadId(row["message_id"]), Is.EqualTo(id));
            Assert.That(ReadInteger(row["attempt_count"]), Is.EqualTo(attempts));
            Assert.That(row.ContainsKey("published_at"), Is.True);
            Assert.That(row.ContainsKey("outbox_partition"), Is.False);
            Assert.That(row.ContainsKey("outbox_position"), Is.False);
            Assert.That(row.ContainsKey("last_error_code"), Is.False);
        });
    }

    private OutboxPublisher Publisher(IAmazonSQS sqs, string consumer = "OS", string name = "local-test") =>
        new(store, sqs, new OutboxDestinations(new Dictionary<string, string> { [consumer] = name }),
            NullLogger<OutboxPublisher>.Instance);

    private static Guid ReadMessageId(string message)
    {
        using var json = JsonDocument.Parse(message);
        return json.RootElement.GetProperty("message_id").GetGuid();
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ControlledSqs() : AmazonSQSClient(new BasicAWSCredentials("local", "local"),
        new AmazonSQSConfig { ServiceURL = "https://127.0.0.1:1", AuthenticationRegion = "us-east-1" })
    {
        public List<string> Bodies { get; } = [];
        public List<string> TraceParents { get; } = [];
        public Func<CancellationToken, Task<SendMessageResponse>> Send { get; set; } =
            _ => Task.FromResult(new SendMessageResponse());

        public override Task<GetQueueUrlResponse> GetQueueUrlAsync(GetQueueUrlRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new GetQueueUrlResponse { QueueUrl = Config.ServiceURL + "/" + request.QueueName });

        public override Task<SendMessageResponse> SendMessageAsync(SendMessageRequest request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.MessageBody);
            Assert.That(request.MessageAttributes.Keys, Is.EquivalentTo(new[] { "traceparent" }));
            Assert.That(request.MessageAttributes["traceparent"].DataType, Is.EqualTo("String"));
            TraceParents.Add(request.MessageAttributes["traceparent"].StringValue);
            return Send(cancellationToken);
        }
    }

    private sealed class LoopbackCertificateFactory(X509Certificate2 root) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (request, certificate, _, errors) =>
            {
                if (request.RequestUri is not { Scheme: "https", Host: "127.0.0.1" } || certificate is null ||
                    (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
                    return false;

                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(root);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.ApplicationPolicy.Add(new("1.3.6.1.5.5.7.3.1"));
                return chain.Build(certificate);
            }
        });
    }
}
