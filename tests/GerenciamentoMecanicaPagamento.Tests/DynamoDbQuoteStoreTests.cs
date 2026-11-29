using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed class DynamoDbQuoteStoreTests
{
    private const string QuotesTable = "mecanica-test-pagamento-quotes";
    private const string EventsTable = "mecanica-test-pagamento-integration-events";
    private const int DynamoDbPort = 8000;
    private IContainer container = null!;
    private AmazonDynamoDBClient client = null!;
    private IQuoteStore store = null!;

    [OneTimeSetUp]
    public async Task StartDynamoDbAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        container = new ContainerBuilder("amazon/dynamodb-local:3.3.2")
            .WithCommand("-jar", "DynamoDBLocal.jar", "-inMemory", "-sharedDb")
            .WithPortBinding(DynamoDbPort, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(DynamoDbPort))
            .Build();
        await container.StartAsync(deadline.Token);

        client = new AmazonDynamoDBClient(new BasicAWSCredentials("local", "local"), new AmazonDynamoDBConfig
        {
            ServiceURL = $"http://{container.Hostname}:{container.GetMappedPublicPort(DynamoDbPort)}",
            AuthenticationRegion = "us-east-1"
        });
        await client.CreateTableAsync(new CreateTableRequest
        {
            TableName = QuotesTable,
            BillingMode = BillingMode.PAY_PER_REQUEST,
            AttributeDefinitions = [new("order_id", ScalarAttributeType.S), new("version", ScalarAttributeType.N)],
            KeySchema = [new("order_id", KeyType.HASH), new("version", KeyType.RANGE)]
        }, deadline.Token);
        await client.CreateTableAsync(new CreateTableRequest
        {
            TableName = EventsTable,
            BillingMode = BillingMode.PAY_PER_REQUEST,
            AttributeDefinitions = [new("event_key", ScalarAttributeType.S)],
            KeySchema = [new("event_key", KeyType.HASH)]
        }, deadline.Token);
        store = new DynamoDbQuoteStore(client, QuotesTable, EventsTable);
    }

    [OneTimeTearDown]
    public async Task StopDynamoDbAsync()
    {
        client?.Dispose();
        if (container is not null)
            await container.DisposeAsync();
    }

    [Test]
    public async Task ReadsNumericVersionsAndKeepsTheOfferedPricesAfterReservationRevision()
    {
        var scenario = new Scenario(store);
        Assert.That(await store.FindLatestAsync(scenario.OrderId, default), Is.Null);
        var initialRequest = scenario.Issue(version: 2);
        var first = await scenario.Service.IssueAsync(initialRequest);
        var raw = await client.GetItemAsync(QuotesTable, new()
        {
            ["order_id"] = new() { S = scenario.OrderId.ToString("D") },
            ["version"] = new() { N = "2" }
        }, true);
        Assert.Multiple(() =>
        {
            Assert.That(raw.Item["currency"].S, Is.EqualTo("BRL"));
            Assert.That(raw.Item["status"].S, Is.EqualTo("AWAITING_DECISION"));
            Assert.That(raw.Item["total"].N, Is.EqualTo("38.1"));
            Assert.That(raw.Item["items"].L[0].M["unit_price"].N, Is.EqualTo("10.02"));
            Assert.That(raw.Item["items"].L[0].M["reference_hours"].N, Is.EqualTo("1.25"));
            Assert.That(raw.Item["items"].L[0].M["reference_hourly_rate"].N, Is.EqualTo("8.012"));
            Assert.That(raw.Item["items"].L[1].M["unit_price"].N, Is.EqualTo("4.02"));
        });

        var decision = await scenario.Service.DecideAsync(scenario.Decide(2, QuoteDecisionType.RequestChanges, "Rever o óleo"));
        var revised = scenario.Reservation with
        {
            LockOperationId = Guid.NewGuid(),
            Materials = [scenario.Reservation.Materials[0] with { Name = "Outro óleo", UnitPrice = 8m }]
        };
        scenario.Reservation = revised;
        var latest = await scenario.Service.IssueAsync(scenario.Issue(10));
        var replay = await scenario.Service.IssueAsync(initialRequest);
        var historical = await store.FindAsync(scenario.OrderId, 2, default);
        var queriedLatest = await store.FindLatestAsync(scenario.OrderId, default);
        var guard = await store.FindAsync(scenario.OrderId, 0, default);

        Assert.Multiple(() =>
        {
            Assert.That(latest.Total, Is.EqualTo(46.06m));
            Assert.That(queriedLatest!.Version, Is.EqualTo(10));
            Assert.That(queriedLatest.LockOperationId, Is.EqualTo(revised.LockOperationId));
            Assert.That(historical!.Items, Is.EqualTo(first.Items));
            Assert.That(historical.IssuedAt, Is.EqualTo(first.IssuedAt));
            Assert.That(historical.Total, Is.EqualTo(38.10m));
            Assert.That(historical.Decision, Is.EqualTo(decision.Decision));
            Assert.That(replay.Items, Is.EqualTo(first.Items));
            Assert.That(guard, Is.Null);
        });
        Assert.That(await store.TryDecideAsync(decision, default), Is.False);
        Assert.That(await store.FindAsync(scenario.OrderId, 9, default), Is.Null);
        Assert.That(await store.FindLatestAsync(scenario.OrderId, default), Has.Property(nameof(Quote.Status)).EqualTo(QuoteStatus.AwaitingDecision));
    }

    [TestCase(QuoteDecisionType.Approve, QuoteStatus.Approved, "QuoteApproved", "OS")]
    [TestCase(QuoteDecisionType.Reject, QuoteStatus.Rejected, "QuoteRejected", "CATALOG_STOCK")]
    [TestCase(QuoteDecisionType.RequestChanges, QuoteStatus.ChangesRequested, "QuoteChangesRequested", "CATALOG_STOCK")]
    public async Task RecordsAStableDecisionAndItsEventOnce(QuoteDecisionType type, QuoteStatus status, string eventType, string destination)
    {
        var scenario = new Scenario(store);
        var issue = scenario.Issue(1);
        await scenario.Service.IssueAsync(issue);
        var issueEvent = await GetEventAsync(issue, "issued");
        var issuanceReplay = await scenario.Service.IssueAsync(issue);
        var issueEventAfterReplay = await GetEventAsync(issue, "issued");

        var request = scenario.Decide(1, type, type == QuoteDecisionType.RequestChanges ? "Rever preço" : null);
        var first = await scenario.Service.DecideAsync(request);
        var published = await GetEventAsync(issue, "decision");
        scenario.Clock.Now = scenario.Clock.Now.AddHours(1);
        var replay = await scenario.Service.DecideAsync(request);
        var publishedAfterReplay = await GetEventAsync(issue, "decision");
        var payload = published["message"].M;
        Assert.Multiple(() =>
        {
            Assert.That(issuanceReplay.Status, Is.EqualTo(QuoteStatus.AwaitingDecision));
            Assert.That(issueEvent["message"].M["message_type"].S, Is.EqualTo("QuoteIssued"));
            Assert.That(issueEvent["message"].M["operation_id"].S, Is.EqualTo(issue.OperationId.ToString("D")));
            Assert.That(issueEventAfterReplay["message_id"].S, Is.EqualTo(issueEvent["message_id"].S));
            Assert.That(first.Status, Is.EqualTo(status));
            Assert.That(replay.Decision, Is.EqualTo(first.Decision));
            Assert.That(published["status"].S, Is.EqualTo("PENDING"));
            Assert.That(published["destination"].S, Is.EqualTo(destination));
            Assert.That(payload["message_type"].S, Is.EqualTo(eventType));
            Assert.That(payload["quote_version"].N, Is.EqualTo("1"));
            Assert.That(payload["decided_at"].S, Is.EqualTo("2026-11-29T12:00:00.0000000Z"));
            Assert.That(payload.GetValueOrDefault("lock_operation_id")?.S,
                Is.EqualTo(type == QuoteDecisionType.Approve ? null : issue.OperationId.ToString("D")));
            Assert.That(publishedAfterReplay["message_id"].S, Is.EqualTo(published["message_id"].S));
        });
    }

    [Test]
    public async Task OnlyOneOfTwoCompetingDecisionsCanCommit()
    {
        var scenario = new Scenario(store);
        var issue = scenario.Issue(1);
        var current = await scenario.Service.IssueAsync(issue);
        var now = scenario.Clock.Now;
        var approve = current.Decide(scenario.CustomerId, QuoteDecisionType.Approve, null, now);
        var reject = current.Decide(scenario.CustomerId, QuoteDecisionType.Reject, null, now);

        var results = await Task.WhenAll(store.TryDecideAsync(approve, default), store.TryDecideAsync(reject, default));
        var winner = results[0] ? approve : reject;
        var stored = await store.FindAsync(scenario.OrderId, 1, default);
        var decisionEvent = await GetEventAsync(issue, "decision");
        Assert.Multiple(() =>
        {
            Assert.That(results.Count(success => success), Is.EqualTo(1));
            Assert.That(stored!.Decision, Is.EqualTo(winner.Decision));
            Assert.That(decisionEvent["message"].M["message_type"].S,
                Is.EqualTo(results[0] ? "QuoteApproved" : "QuoteRejected"));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task OnlyOneOfTwoConcurrentVersionsCanBeIssued(bool afterRevision)
    {
        var scenario = new Scenario(store);
        if (afterRevision)
        {
            var initial = await scenario.Service.IssueAsync(scenario.Issue(1));
            var newLock = new Quote(scenario.OrderId, 2, Guid.NewGuid(), scenario.Clock.Now, scenario.Items);
            var oldLock = new Quote(scenario.OrderId, 2, initial.LockOperationId, scenario.Clock.Now, scenario.Items);
            Assert.That(await store.TryIssueAsync(newLock, 1, default), Is.False);

            await scenario.Service.DecideAsync(scenario.Decide(1, QuoteDecisionType.RequestChanges));
            Assert.That(await store.TryIssueAsync(oldLock, 1, default), Is.False);
        }

        var firstCandidate = new Quote(scenario.OrderId, 2, Guid.NewGuid(), scenario.Clock.Now, scenario.Items);
        var secondCandidate = new Quote(scenario.OrderId, 3, Guid.NewGuid(), scenario.Clock.Now, scenario.Items);
        int? previous = afterRevision ? 1 : null;
        var results = await Task.WhenAll(store.TryIssueAsync(firstCandidate, previous, default),
            store.TryIssueAsync(secondCandidate, previous, default));
        var winning = await store.FindLatestAsync(scenario.OrderId, default);
        var losing = await store.FindAsync(scenario.OrderId, results[0] ? 3 : 2, default);
        Assert.Multiple(() =>
        {
            Assert.That(results.Count(success => success), Is.EqualTo(1));
            Assert.That(winning!.Version, Is.EqualTo(results[0] ? 2 : 3));
            Assert.That(losing, Is.Null);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task FailureToInsertTheEventRollsBackTheQuoteChange(bool deciding)
    {
        var scenario = new Scenario(store);
        var issue = scenario.Issue(1);
        if (deciding)
            await scenario.Service.IssueAsync(issue);
        var key = EventKey(issue, deciding ? "decision" : "issued");
        await client.PutItemAsync(EventsTable, key);

        async Task OperateAsync()
        {
            if (deciding)
                await scenario.Service.DecideAsync(scenario.Decide(1, QuoteDecisionType.Approve));
            else
                await scenario.Service.IssueAsync(issue);
        }

        var failure = Assert.ThrowsAsync<TransactionCanceledException>(OperateAsync);
        Assert.That(failure!.CancellationReasons[^1].Code, Is.EqualTo("ConditionalCheckFailed"));
        var current = await store.FindLatestAsync(scenario.OrderId, default);
        if (deciding)
        {
            Assert.That(current!.Status, Is.EqualTo(QuoteStatus.AwaitingDecision));
            Assert.That(current.Decision, Is.Null);
        }
        else
            Assert.That(current, Is.Null);

        await client.DeleteItemAsync(EventsTable, key);
        await OperateAsync();
        var afterRetry = await store.FindLatestAsync(scenario.OrderId, default);
        Assert.That(afterRetry!.Status, Is.EqualTo(deciding ? QuoteStatus.Approved : QuoteStatus.AwaitingDecision));
    }

    private async Task<Dictionary<string, AttributeValue>> GetEventAsync(IssueQuoteRequest issue, string action) =>
        (await client.GetItemAsync(EventsTable, EventKey(issue, action), true)).Item;

    private static Dictionary<string, AttributeValue> EventKey(IssueQuoteRequest issue, string action) =>
        new() { ["event_key"] = new() { S = $"outbox#quote#{issue.OrderId:D}#{issue.QuoteVersion}#{action}" } };

    private sealed class Scenario : IReservationReader, IOrderCustomerAccess
    {
        public Guid OrderId { get; } = Guid.NewGuid();
        public Guid CustomerId { get; } = Guid.NewGuid();
        public TestClock Clock { get; } = new();
        public QuoteService Service { get; }
        public OrderReservation Reservation { get; set; }
        public QuoteItem[] Items { get; } = [new(QuoteItemType.Material, Guid.NewGuid(), "Filtro", 1, 10m, 10m)];

        public Scenario(IQuoteStore store)
        {
            Reservation = new(OrderId, ReservationStatus.Locked, Guid.NewGuid(),
                [new(Guid.NewGuid(), "Troca de óleo", 3, 1.25m, 8.012m)], [new(Guid.NewGuid(), "Óleo", 2, 4.015m)]);
            Service = new(store, this, this, Clock);
        }

        public IssueQuoteRequest Issue(int version) => new(OrderId, version, Reservation.LockOperationId!.Value);
        public DecideQuoteRequest Decide(int version, QuoteDecisionType type, string? comment = null) =>
            new(OrderId, version, CustomerId, type, comment);

        public Task<OrderReservation?> GetAsync(Guid orderId, CancellationToken cancellationToken) => Task.FromResult<OrderReservation?>(Reservation);
        public Task<OrderCustomerAccess> CheckAsync(Guid orderId, Guid customerId, CancellationToken cancellationToken) =>
            Task.FromResult(OrderCustomerAccess.Allowed);
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
