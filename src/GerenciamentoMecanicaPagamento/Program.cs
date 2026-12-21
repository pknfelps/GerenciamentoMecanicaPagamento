using GerenciamentoMecanica.Observability;
using GerenciamentoMecanicaPagamento.Infrastructure.Observability;
using GerenciamentoMecanica.OpenApi;
using GerenciamentoMecanicaPagamento.Infrastructure;
using GerenciamentoMecanicaPagamento.Infrastructure.Authentication;
using Amazon;
using Amazon.DynamoDBv2;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Endpoints;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;
using GerenciamentoMecanicaPagamento.Infrastructure.Messaging;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

var resumeOutbox = args is ["--resume-outbox", ..];
var resumeNotification = args is ["--resume-notification", ..];
var replaceCharge = args is ["--replace-charge", ..];
var cancelCharge = args is ["--cancel-charge", ..];
var refundCharge = args is ["--refund-charge", ..];
var compensateQuote = args is ["--compensate-quote", ..];
var commandOnly = resumeOutbox || resumeNotification || replaceCharge || cancelCharge || refundCharge || compensateQuote;
var builder = WebApplication.CreateBuilder(commandOnly ? [] : args);
builder.Logging.AddJsonConsole(options => options.IncludeScopes = true);
builder.AddServiceObservability("mecanica-pagamento");
builder.Services.AddWorkloadAuthorization();
builder.Services.AddHealthChecks()
    .AddCheck<PaymentStorageHealthCheck>("dynamodb", tags: ["ready"], timeout: TimeSpan.FromSeconds(2));
builder.Services.AddSingleton<IAmazonDynamoDB>(_ =>
    new AmazonDynamoDBClient(RegionEndpoint.GetBySystemName(GetDynamoSetting("Region"))));
builder.Services.AddMetrics();
if (!commandOnly) builder.Services.AddSingleton<QuoteWaitTelemetry>();
builder.Services.AddSingleton<IQuoteStore>(services =>
    new DynamoDbQuoteStore(services.GetRequiredService<IAmazonDynamoDB>(),
        GetDynamoSetting("QuotesTable"), GetDynamoSetting("IntegrationEventsTable"),
        services.GetService<QuoteWaitTelemetry>(), services.GetRequiredService<ILogger<DynamoDbQuoteStore>>()));

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<DynamoDbPaymentLedger>(services =>
    new DynamoDbPaymentLedger(services.GetRequiredService<IAmazonDynamoDB>(),
        services.GetRequiredService<IQuoteStore>(), services.GetRequiredService<TimeProvider>(),
        new(GetDynamoSetting("ChargesTable"), GetDynamoSetting("OrderChargeStateTable"),
            GetDynamoSetting("PaymentsTable"), GetDynamoSetting("IntegrationEventsTable"),
            GetDynamoSetting("ChargesByOrderIndex")), services.GetRequiredService<ILogger<DynamoDbPaymentLedger>>()));

builder.Services.AddSingleton<IPaymentLedger>(services => services.GetRequiredService<DynamoDbPaymentLedger>());
builder.Services.AddSingleton<IPaymentNotificationLedger>(services => services.GetRequiredService<DynamoDbPaymentLedger>());
builder.Services.AddSingleton<IIntegrationEventStore>(services =>
    new DynamoDbIntegrationEventStore(services.GetRequiredService<IAmazonDynamoDB>(),
        GetDynamoSetting("IntegrationEventsTable"), services.GetRequiredService<TimeProvider>(), services.GetRequiredService<ILogger<DynamoDbIntegrationEventStore>>()));

builder.Services.AddSingleton(services => new DynamoDbInbox(services.GetRequiredService<IAmazonDynamoDB>(),
    GetDynamoSetting("IntegrationEventsTable")));
builder.Services.AddSingleton(services => new DynamoDbOutboxStore(services.GetRequiredService<IAmazonDynamoDB>(),
    GetDynamoSetting("IntegrationEventsTable"), services.GetRequiredService<TimeProvider>(), services.GetRequiredService<ILogger<DynamoDbOutboxStore>>()));
if (!commandOnly || replaceCharge || cancelCharge)
{
    OrderCustomerHttpAccess.Register(builder.Services, builder.Configuration);
}
if (!commandOnly || replaceCharge || cancelCharge || refundCharge)
    MercadoPagoOrdersClient.Register(builder.Services, builder.Configuration,
        builder.Environment.IsEnvironment("Bdd"));

if (!commandOnly)
{
    await AwsRuntimeSecretStore.ConfigureJwtAsync(builder.Configuration);
    builder.Services.AddCustomerAuthorization(builder.Configuration);
    CatalogStockHttpReader.Register(builder.Services, builder.Configuration);
    MercadoPagoWebhookSecret.Register(builder.Services, builder.Configuration);
    builder.Services.AddScoped<PaymentDetailsReader>();
    builder.Services.AddOutbox(builder.Configuration);
    builder.Services.AddInbox(builder.Configuration);
    builder.Services.AddNotificationWorker(builder.Configuration);
    if (builder.Configuration.GetValue<bool>("Telemetry:Enabled"))
    {
        builder.Services.AddSingleton<IQuoteWaitReader>(services => new DynamoDbQuoteWaitReader(
            services.GetRequiredService<IAmazonDynamoDB>(), GetDynamoSetting("QuotesTable"), services.GetRequiredService<TimeProvider>()));
        builder.Services.AddHostedService<QuoteWaitWorker>();
    }
}

builder.Services.AddPublicOpenApi();

await using var app = builder.Build();
if (commandOnly)
{
    using var commandTelemetry = new CommandTelemetry(app.Services);
    Environment.ExitCode = args[0] switch
    {
        "--resume-outbox" => await OutboxRegistration.ResumeAsync(args, app.Services),
        "--resume-notification" => await NotificationRegistration.ResumeAsync(args, app.Services),
        "--cancel-charge" => await ChargeCancellationCommand.RunAsync(args, app.Services),
        "--refund-charge" => await ChargeRefundCommand.RunAsync(args, app.Services),
        "--compensate-quote" => await QuoteCompensationCommand.RunAsync(args, app.Services),
        _ => await ChargeReplacementCommand.RunAsync(args, app.Services)
    };
    return;
}

app.UseAuthentication();
app.UseAuthorization();
app.MapQuoteDecisions();
app.MapPaymentDetails();
app.MapMercadoPagoWebhook();
app.MapHealthChecks("/health/startup", new HealthCheckOptions { Predicate = _ => false }).DisableHttpMetrics();
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).DisableHttpMetrics();
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") }).DisableHttpMetrics();
await app.RunAsync();

string GetDynamoSetting(string name) =>
    builder.Configuration[$"DynamoDb:{name}"] is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Configure DynamoDb:{name} para acessar o armazenamento de Pagamento.");
