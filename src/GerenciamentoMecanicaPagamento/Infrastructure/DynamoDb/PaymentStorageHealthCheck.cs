using Amazon.DynamoDBv2;
using Amazon.Runtime;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

internal sealed class PaymentStorageHealthCheck(IAmazonDynamoDB client, IConfiguration configuration) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        var chargeIndex = configuration["DynamoDb:ChargesByOrderIndex"];
        if (string.IsNullOrWhiteSpace(chargeIndex))
            return HealthCheckResult.Unhealthy("The charge history index is not configured.");

        try
        {
            var tables = await Task.WhenAll(
                IsActiveAsync("QuotesTable", cancellationToken),
                IsActiveAsync("ChargesTable", cancellationToken, chargeIndex),
                IsActiveAsync("OrderChargeStateTable", cancellationToken),
                IsActiveAsync("PaymentsTable", cancellationToken),
                IsActiveAsync("IntegrationEventsTable", cancellationToken,
                    DynamoDbOutbox.Index, DynamoDbIntegrationEventStore.WorkIndex));

            return tables.All(active => active)
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy("A payment table or index is not active.");
        }
        catch (Exception error) when (error is AmazonServiceException or AmazonClientException or HttpRequestException)
        {
            return HealthCheckResult.Unhealthy("Payment storage is unavailable.");
        }
    }

    private async Task<bool> IsActiveAsync(string setting, CancellationToken cancellationToken, params string[] indexes)
    {
        var name = configuration[$"DynamoDb:{setting}"];
        if (string.IsNullOrWhiteSpace(name))
            return false;

        var response = await client.DescribeTableAsync(name, cancellationToken);
        return response.Table?.TableStatus == TableStatus.ACTIVE &&
            indexes.All(index => response.Table.GlobalSecondaryIndexes?.Any(candidate =>
                candidate.IndexName == index && candidate.IndexStatus == IndexStatus.ACTIVE) == true);
    }
}
