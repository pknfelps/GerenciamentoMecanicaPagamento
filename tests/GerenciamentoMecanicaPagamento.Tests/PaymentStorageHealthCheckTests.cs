using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed class PaymentStorageHealthCheckTests : DynamoDbLocalTests
{
    [TestCase("DynamoDb:PaymentsTable", "missing-payment-table")]
    [TestCase("DynamoDb:ChargesByOrderIndex", "MissingIndex")]
    [TestCase("DynamoDb:QuotesTable", "")]
    public async Task ReportsUnhealthyWhenARequiredTableOrIndexIsMissing(string setting, string value)
    {
        using var configuration = CreateConfiguration();
        configuration[setting] = value;
        var check = new PaymentStorageHealthCheck(Client, configuration);

        var health = await check.CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);

        Assert.That(health.Status, Is.EqualTo(HealthStatus.Unhealthy));
    }

    [Test]
    public async Task ReportsHealthyWhenAllPaymentTablesAndIndexesAreActive()
    {
        using var configuration = CreateConfiguration();
        var check = new PaymentStorageHealthCheck(Client, configuration);

        var health = await check.CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);

        Assert.That(health.Status, Is.EqualTo(HealthStatus.Healthy));
    }

    private static ConfigurationManager CreateConfiguration() => new()
    {
        ["DynamoDb:QuotesTable"] = QuotesTable,
        ["DynamoDb:ChargesTable"] = ChargesTable,
        ["DynamoDb:OrderChargeStateTable"] = OrderChargeStateTable,
        ["DynamoDb:PaymentsTable"] = PaymentsTable,
        ["DynamoDb:IntegrationEventsTable"] = EventsTable,
        ["DynamoDb:ChargesByOrderIndex"] = ChargesByOrder
    };
}
