using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

internal static class DynamoDbTransactions
{
    public static async Task<bool> TryWriteAsync(IAmazonDynamoDB client, List<TransactWriteItem> writes,
        int conditionalWrites, CancellationToken cancellationToken)
    {
        var request = new TransactWriteItemsRequest
        {
            TransactItems = writes,
            ClientRequestToken = Guid.NewGuid().ToString("D")
        };

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await client.TransactWriteItemsAsync(request, cancellationToken);
                return true;
            }
            catch (TransactionCanceledException e) when (e.CancellationReasons is { } reasons &&
                reasons.Take(conditionalWrites).Any(reason => reason.Code == "ConditionalCheckFailed") &&
                reasons.All(reason => reason.Code is "None" or "ConditionalCheckFailed"))
            {
                return false;
            }
            catch (TransactionCanceledException e) when (attempt < 3 &&
                e.CancellationReasons?.Any(reason => reason.Code == "TransactionConflict") == true &&
                e.CancellationReasons.All(reason => reason.Code is "None" or "TransactionConflict"))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(20, 50) * attempt), cancellationToken);
            }
        }
    }
}
