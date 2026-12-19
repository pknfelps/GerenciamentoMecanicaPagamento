using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

namespace GerenciamentoMecanicaPagamento.Tests;

public abstract class DynamoDbLocalTests
{
    protected const string QuotesTable = "mecanica-test-pagamento-quotes";
    protected const string EventsTable = "mecanica-test-pagamento-integration-events";
    protected const string ChargesTable = "mecanica-test-pagamento-charges";
    protected const string OrderChargeStateTable = "mecanica-test-pagamento-order-charge-state";
    protected const string PaymentsTable = "mecanica-test-pagamento-payments";
    protected const string ChargesByOrder = "ChargesByOrder";
    private const int DynamoDbPort = 8000;
    private IContainer container = null!;
    protected AmazonDynamoDBClient Client { get; private set; } = null!;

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

        Client = new AmazonDynamoDBClient(new BasicAWSCredentials("local", "local"), new AmazonDynamoDBConfig
        {
            ServiceURL = $"http://{container.Hostname}:{container.GetMappedPublicPort(DynamoDbPort)}",
            AuthenticationRegion = "us-east-1"
        });
        await Client.CreateTableAsync(new CreateTableRequest
        {
            TableName = QuotesTable,
            BillingMode = BillingMode.PAY_PER_REQUEST,
            AttributeDefinitions = [new("order_id", ScalarAttributeType.S), new("version", ScalarAttributeType.N),
                new(DynamoDbQuoteWaitReader.PartitionAttribute, ScalarAttributeType.S), new("issued_at", ScalarAttributeType.S)],
            KeySchema = [new("order_id", KeyType.HASH), new("version", KeyType.RANGE)],
            GlobalSecondaryIndexes = [new()
            {
                IndexName = DynamoDbQuoteWaitReader.Index,
                KeySchema = [new(DynamoDbQuoteWaitReader.PartitionAttribute, KeyType.HASH), new("issued_at", KeyType.RANGE)],
                Projection = new() { ProjectionType = ProjectionType.KEYS_ONLY }
            }]
        }, deadline.Token);
        await Client.CreateTableAsync(new CreateTableRequest
        {
            TableName = EventsTable,
            BillingMode = BillingMode.PAY_PER_REQUEST,
            AttributeDefinitions =
                [new("event_key", ScalarAttributeType.S), new("outbox_partition", ScalarAttributeType.S),
                    new("outbox_position", ScalarAttributeType.S), new("notification_partition", ScalarAttributeType.S),
                    new("notification_due_at", ScalarAttributeType.S)],
            KeySchema = [new("event_key", KeyType.HASH)],
            GlobalSecondaryIndexes =
            [
                new()
                {
                    IndexName = DynamoDbOutbox.Index,
                    KeySchema = [new("outbox_partition", KeyType.HASH), new("outbox_position", KeyType.RANGE)],
                    Projection = new() { ProjectionType = ProjectionType.KEYS_ONLY }
                },
                new()
                {
                    IndexName = DynamoDbIntegrationEventStore.WorkIndex,
                    KeySchema = [new("notification_partition", KeyType.HASH), new("notification_due_at", KeyType.RANGE)],
                    Projection = new() { ProjectionType = ProjectionType.KEYS_ONLY }
                }
            ]
        }, deadline.Token);
        await CreateTableAsync(OrderChargeStateTable, "order_id", deadline.Token);
        await Client.CreateTableAsync(new CreateTableRequest
        {
            TableName = ChargesTable,
            BillingMode = BillingMode.PAY_PER_REQUEST,
            AttributeDefinitions =
                [new("charge_id", ScalarAttributeType.S), new("order_id", ScalarAttributeType.S), new("created_at", ScalarAttributeType.S)],
            KeySchema = [new("charge_id", KeyType.HASH)],
            GlobalSecondaryIndexes =
            [
                new()
                {
                    IndexName = ChargesByOrder,
                    KeySchema = [new("order_id", KeyType.HASH), new("created_at", KeyType.RANGE)],
                    Projection = new() { ProjectionType = ProjectionType.ALL }
                }
            ]
        }, deadline.Token);
        await Client.CreateTableAsync(new CreateTableRequest
        {
            TableName = PaymentsTable,
            BillingMode = BillingMode.PAY_PER_REQUEST,
            AttributeDefinitions = [new("charge_id", ScalarAttributeType.S), new("provider_payment_id", ScalarAttributeType.S)],
            KeySchema = [new("charge_id", KeyType.HASH), new("provider_payment_id", KeyType.RANGE)]
        }, deadline.Token);
    }

    [OneTimeTearDown]
    public async Task StopDynamoDbAsync()
    {
        Client?.Dispose();
        if (container is not null)
            await container.DisposeAsync();
    }

    private Task<CreateTableResponse> CreateTableAsync(string name, string key, CancellationToken cancellationToken) =>
        Client.CreateTableAsync(new CreateTableRequest
        {
            TableName = name,
            BillingMode = BillingMode.PAY_PER_REQUEST,
            AttributeDefinitions = [new(key, ScalarAttributeType.S)],
            KeySchema = [new(key, KeyType.HASH)]
        }, cancellationToken);
}
