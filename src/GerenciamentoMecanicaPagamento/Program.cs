using Amazon;
using Amazon.DynamoDBv2;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHealthChecks();
builder.Services.AddSingleton<IAmazonDynamoDB>(_ =>
    new AmazonDynamoDBClient(RegionEndpoint.GetBySystemName(GetDynamoSetting("Region"))));
builder.Services.AddSingleton<IQuoteStore>(services =>
    new DynamoDbQuoteStore(services.GetRequiredService<IAmazonDynamoDB>(),
        GetDynamoSetting("QuotesTable"), GetDynamoSetting("IntegrationEventsTable")));

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<DynamoDbPaymentLedger>(services =>
    new DynamoDbPaymentLedger(services.GetRequiredService<IAmazonDynamoDB>(),
        services.GetRequiredService<IQuoteStore>(), services.GetRequiredService<TimeProvider>(),
        new(GetDynamoSetting("ChargesTable"), GetDynamoSetting("OrderChargeStateTable"),
            GetDynamoSetting("PaymentsTable"), GetDynamoSetting("IntegrationEventsTable"),
            GetDynamoSetting("ChargesByOrderIndex"))));

builder.Services.AddSingleton<IPaymentLedger>(services => services.GetRequiredService<DynamoDbPaymentLedger>());
builder.Services.AddSingleton<IPaymentNotificationLedger>(services => services.GetRequiredService<DynamoDbPaymentLedger>());
builder.Services.AddSingleton<IIntegrationEventStore>(services =>
    new DynamoDbIntegrationEventStore(services.GetRequiredService<IAmazonDynamoDB>(),
        GetDynamoSetting("IntegrationEventsTable"), services.GetRequiredService<TimeProvider>()));

var app = builder.Build();
app.MapHealthChecks("/health/live");
app.Run();

string GetDynamoSetting(string name) =>
    builder.Configuration[$"DynamoDb:{name}"] is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Configure DynamoDb:{name} para acessar o armazenamento de Pagamento.");
