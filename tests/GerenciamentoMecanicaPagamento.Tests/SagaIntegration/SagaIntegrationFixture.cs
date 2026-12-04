using System.Text.Json;
using Amazon.SQS.Model;
using Dapper;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;
using GerenciamentoMecanicaPagamento.Infrastructure.Messaging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;
using Catalog = GerenciamentoMecanicaCatalogoEstoque.Application.Reservations;
using CatalogMessages = GerenciamentoMecanicaCatalogoEstoque.Infrastructure.Messaging;
using Orders = GerenciamentoMecanicaOS.Application;
using OrdersData = GerenciamentoMecanicaOS.Infrastructure;
using OrdersModel = GerenciamentoMecanicaOS.Domain;
using OrdersMessages = GerenciamentoMecanicaOS.Infrastructure.Messaging;

namespace GerenciamentoMecanicaPagamento.Tests;

[NonParallelizable, Category("SagaIntegration")]
public sealed partial class SagaIntegrationTests : DynamoDbLocalTests
{
    private static readonly Guid CustomerId = Guid.Parse("b4874602-1d44-4cad-8dc2-039f66865432");
    private static readonly Guid VehicleId = Guid.Parse("a01b6fc0-7316-4fea-8002-083a41c094ed");
    private PostgreSqlContainer postgres = null!;
    private NpgsqlDataSource ordersDb = null!;
    private NpgsqlDataSource catalogDb = null!;
    private WebApplicationFactory<GerenciamentoMecanicaCatalogoEstoque.Controllers.StockController> catalogHost = null!;
    private IServiceScope catalogScope = null!;
    private SagaInboxTransport ordersQueue = null!;
    private SagaInboxTransport catalogQueue = null!;
    private SagaInboxTransport paymentQueue = null!;
    private SagaClock clock = null!;
    private OrdersData.PostgreSqlOrderStore orderStore = null!;
    private Orders.OrdersService orders = null!;
    private CatalogBridge catalog = null!;
    private DynamoDbQuoteStore quotes = null!;
    private DynamoDbInbox paymentInbox = null!;
    private DynamoDbPaymentLedger ledger = null!;
    private DynamoDbIntegrationEventStore notices = null!;
    private ServiceProvider paymentServices = null!;
    private QuoteService pricing = null!;
    private LocalProvider provider = null!;

    [OneTimeSetUp]
    public async Task PrepareRelationalDatabases()
    {
        postgres = new PostgreSqlBuilder("postgres:16.15").WithDatabase("saga_orders").Build();
        await postgres.StartAsync();
        ordersDb = NpgsqlDataSource.Create(postgres.GetConnectionString());
        await ExecuteAsync(ordersDb, "CREATE DATABASE saga_catalog_stock");
        var settings = new NpgsqlConnectionStringBuilder(postgres.GetConnectionString()) { Database = "saga_catalog_stock" };
        catalogDb = NpgsqlDataSource.Create(settings.ConnectionString);
        await ExecuteAsync(ordersDb, await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "SagaOrders.sql")));
        await ExecuteAsync(catalogDb, await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "SagaCatalogStock.sql")));
        catalogHost = new WebApplicationFactory<GerenciamentoMecanicaCatalogoEstoque.Controllers.StockController>()
            .WithWebHostBuilder(builder => builder
                .UseSetting("ConnectionStrings:DefaultConnection", settings.ConnectionString)
                .UseSetting("Jwt:Key", "local-saga-catalog-only-key-at-least-32-characters")
                .UseSetting("Jwt:Issuer", "saga-test").UseSetting("Jwt:Audience", "saga-test")
                .UseSetting("Inbox:Enabled", "false").UseSetting("Outbox:Enabled", "false"));
    }

    [OneTimeTearDown]
    public async Task DisposeRelationalDatabases()
    {
        if (catalogHost is not null)
            await catalogHost.DisposeAsync();
        if (catalogDb is not null)
            await catalogDb.DisposeAsync();
        if (ordersDb is not null)
            await ordersDb.DisposeAsync();
        if (postgres is not null)
            await postgres.DisposeAsync();
    }

    [SetUp]
    public async Task ConnectScenario()
    {
        ordersQueue = await SagaInboxTransport.OpenAsync("os");
        catalogQueue = await SagaInboxTransport.OpenAsync("catalogo-estoque");
        paymentQueue = await SagaInboxTransport.OpenAsync("pagamento");
        catalogScope = catalogHost.Services.CreateScope();
        catalog = new(catalogScope.ServiceProvider.GetRequiredService<Catalog.IReservations>());
        clock = new();
        orderStore = new(ordersDb, clock);
        var references = new OrderReferences(orderStore);
        orders = new(orderStore, references, catalog);
        quotes = new(Client, QuotesTable, EventsTable);
        paymentInbox = new(Client, EventsTable);
        ledger = new(Client, quotes, clock, new(ChargesTable, OrderChargeStateTable, PaymentsTable, EventsTable, ChargesByOrder));
        notices = new(Client, EventsTable, clock);
        pricing = new(quotes, catalog, references, clock);
        provider = new(clock);
        paymentServices = new ServiceCollection()
            .AddSingleton<IQuoteStore>(quotes)
            .AddSingleton<IPaymentLedger>(ledger)
            .AddSingleton<IReservationReader>(catalog)
            .AddSingleton<IOrderPaymentState>(references)
            .AddSingleton<IPaymentProvider>(provider)
            .AddSingleton<TimeProvider>(clock)
            .BuildServiceProvider();
    }

    [TearDown]
    public async Task DisconnectScenario()
    {
        paymentServices?.Dispose();
        catalogScope?.Dispose();
        if (paymentQueue is not null)
            await paymentQueue.DisposeAsync();
        if (catalogQueue is not null)
            await catalogQueue.DisposeAsync();
        if (ordersQueue is not null)
            await ordersQueue.DisposeAsync();
    }

    private async Task<(Guid OrderId, Guid MaterialId)> OpenOrderAsync()
    {
        var materialId = Guid.NewGuid();
        await ExecuteAsync(catalogDb, """
            INSERT INTO stock (id, name, brand, price, amount) VALUES (@Id, @Name, 'Teste', 17.50, 5)
            """, new { Id = materialId, Name = $"Material {materialId:D}" });
        var orderId = await orders.OpenAsync(CustomerId, VehicleId, [], [new(materialId, 2)], default);
        await orders.StartDiagnosisAsync(orderId, default);
        return (orderId, materialId);
    }

    private async Task<OrdersModel.OrderState> StateAsync(Guid order) => (await orderStore.FindAsync(order, default))!;

    private async Task<(int Available, int Reserved)> BalanceAsync(Guid material)
    {
        await using var connection = await catalogDb.OpenConnectionAsync();
        return await connection.QuerySingleAsync<(int, int)>(
            "SELECT amount, reserved_amount FROM stock WHERE id = @Id", new { Id = material });
    }

    private async Task<long> HistoryAsync(Guid order, string reason)
    {
        await using var connection = await ordersDb.OpenConnectionAsync();
        return await connection.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM order_status_history WHERE order_id = @Order AND reason = @Reason", new { Order = order, Reason = reason });
    }

    private async Task PublishOrdersAsync(string type, SagaInboxTransport to)
    {
        var publisher = new OrdersMessages.OutboxPublisher(ordersDb, to.Client,
            new(new Dictionary<string, string> { [type] = QueueName(to) }), clock, NullLogger<OrdersMessages.OutboxPublisher>.Instance);
        Assert.That(await publisher.PublishNextAsync(default), Is.True, type);
    }

    private async Task PublishCatalogAsync(string type, SagaInboxTransport to)
    {
        var publisher = new CatalogMessages.OutboxPublisher(catalogDb, to.Client,
            new(new Dictionary<string, string> { [type] = QueueName(to) }), clock, NullLogger<CatalogMessages.OutboxPublisher>.Instance);
        Assert.That(await publisher.PublishNextAsync(default), Is.True, type);
    }

    private Task<bool> PublishPaymentAsync()
    {
        var destinations = new Dictionary<string, string>
        {
            ["OS"] = QueueName(ordersQueue),
            ["CATALOG_STOCK"] = QueueName(catalogQueue)
        };
        return new OutboxPublisher(new(Client, EventsTable, clock), paymentQueue.Client, new(destinations),
            NullLogger<OutboxPublisher>.Instance).PublishNextAsync(default);
    }

    private Task<Delivery> ReceivePaymentAsync(Guid order, string type, bool applied = true) =>
        DeliverAsync(paymentQueue, order, type, body => new PaymentInboxHandler(paymentInbox, quotes, ledger,
            paymentServices, clock, NullLogger<PaymentInboxHandler>.Instance).HandleAsync(body, default), applied);

    private Task<Delivery> ReceiveCatalogAsync(Guid order, string type) => DeliverAsync(catalogQueue, order, type,
        async body => (await catalog.Reservations.ApplySignalAsync(CatalogMessages.ReservationSqsMessage.Read(body).ToSignal())).Error is null);

    private Task<Delivery> ReceiveOrdersAsync(Guid order, string type) => DeliverAsync(ordersQueue, order, type, async body =>
    {
        var message = OrdersMessages.OrderSqsMessage.Read(body);
        return await orderStore.ConsumeAsync(message.Envelope.OrderId, message.Envelope.MessageId, message.Signal, default)
            != OrdersModel.SignalResult.AwaitingPrerequisite;
    });

    private static async Task<Delivery> DeliverAsync(SagaInboxTransport queue, Guid order, string type,
        Func<string, Task<bool>> consume, bool applied = true)
    {
        var message = (await queue.Client.ReceiveMessageAsync(new ReceiveMessageRequest
        {
            QueueUrl = queue.QueueUrl, MaxNumberOfMessages = 1, WaitTimeSeconds = 2
        })).Messages?.SingleOrDefault();
        Assert.That(message, Is.Not.Null, type);
        using var body = JsonDocument.Parse(message!.Body);
        var payload = body.RootElement;
        var messageId = payload.GetProperty("message_id").GetGuid();
        Assert.That(payload.GetProperty("order_id").GetGuid(), Is.EqualTo(order));
        Assert.That(payload.GetProperty("message_type").GetString(), Is.EqualTo(type));
        var handled = await consume(message.Body);
        Assert.That(handled, Is.EqualTo(applied), type);
        if (handled)
            await queue.Client.DeleteMessageAsync(queue.QueueUrl, message.ReceiptHandle);
        TestContext.Out.WriteLine($"{type}: order_id={order:D} message_id={messageId:D} confirmado={handled}");
        return new(messageId, message.Body, payload.Clone());
    }

    private static string QueueName(SagaInboxTransport queue) => new Uri(queue.QueueUrl).Segments[^1];

    private static async Task ExecuteAsync(NpgsqlDataSource database, string sql, object? parameters = null)
    {
        await using var connection = await database.OpenConnectionAsync();
        await connection.ExecuteAsync(sql, parameters);
    }

    private sealed record Delivery(Guid Id, string Body, JsonElement Payload);

    private sealed class SagaClock : TimeProvider
    {
        private TimeSpan offset;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + offset;
        public void Advance(TimeSpan duration) => offset += duration;
    }
}
