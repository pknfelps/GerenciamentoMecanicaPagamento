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
builder.Services.AddSingleton<IPaymentLedger>(services =>
    new DynamoDbPaymentLedger(services.GetRequiredService<IAmazonDynamoDB>(),
        services.GetRequiredService<IQuoteStore>(), services.GetRequiredService<TimeProvider>(),
        new(GetDynamoSetting("ChargesTable"), GetDynamoSetting("OrderChargeStateTable"),
            GetDynamoSetting("PaymentsTable"), GetDynamoSetting("IntegrationEventsTable"),
            GetDynamoSetting("ChargesByOrderIndex"))));

var app = builder.Build();
app.MapHealthChecks("/health/live");
app.Run();

string GetDynamoSetting(string name) =>
    builder.Configuration[$"DynamoDb:{name}"] is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Configure DynamoDb:{name} para acessar o armazenamento de Pagamento.");
