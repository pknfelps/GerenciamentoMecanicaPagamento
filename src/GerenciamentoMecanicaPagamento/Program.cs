using GerenciamentoMecanicaPagamento.Infrastructure;
using GerenciamentoMecanicaPagamento.Infrastructure.Authentication;
using Amazon;
using Amazon.DynamoDBv2;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Endpoints;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;
using GerenciamentoMecanicaPagamento.Infrastructure.Messaging;

var resumeOutbox = args is ["--resume-outbox", ..];
var resumeNotification = args is ["--resume-notification", ..];
var commandOnly = resumeOutbox || resumeNotification;
var builder = WebApplication.CreateBuilder(commandOnly ? [] : args);
builder.Services.AddWorkloadAuthorization();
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

builder.Services.AddSingleton(services => new DynamoDbInbox(services.GetRequiredService<IAmazonDynamoDB>(),
    GetDynamoSetting("IntegrationEventsTable")));
builder.Services.AddSingleton(services => new DynamoDbOutboxStore(services.GetRequiredService<IAmazonDynamoDB>(),
    GetDynamoSetting("IntegrationEventsTable"), services.GetRequiredService<TimeProvider>()));
if (!commandOnly)
{
    builder.Services.AddCustomerAuthorization(builder.Configuration);
    CatalogStockHttpReader.Register(builder.Services, builder.Configuration);
    OrderCustomerHttpAccess.Register(builder.Services, builder.Configuration);
    MercadoPagoOrdersClient.Register(builder.Services, builder.Configuration);
    builder.Services.AddScoped<PaymentDetailsReader>();
    builder.Services.AddOutbox(builder.Configuration);
    builder.Services.AddInbox(builder.Configuration);
    builder.Services.AddNotificationWorker(builder.Configuration);
}

await using var app = builder.Build();
if (commandOnly)
{
    Environment.ExitCode = resumeOutbox
        ? await OutboxRegistration.ResumeAsync(args, app.Services)
        : await NotificationRegistration.ResumeAsync(args, app.Services);
    return;
}

app.UseAuthentication();
app.UseAuthorization();
app.MapQuoteDecisions();
app.MapPaymentDetails();
app.MapHealthChecks("/health/live");
await app.RunAsync();

string GetDynamoSetting(string name) =>
    builder.Configuration[$"DynamoDb:{name}"] is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Configure DynamoDb:{name} para acessar o armazenamento de Pagamento.");
