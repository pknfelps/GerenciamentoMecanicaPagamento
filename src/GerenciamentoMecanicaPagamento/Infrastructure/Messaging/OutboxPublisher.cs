using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

namespace GerenciamentoMecanicaPagamento.Infrastructure.Messaging;

internal sealed record OutboxDestinations(IReadOnlyDictionary<string, string> QueueNames);

internal sealed class OutboxPublisher(DynamoDbOutboxStore store, IAmazonSQS sqs, OutboxDestinations destinations,
    ILogger<OutboxPublisher> logger)
{
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);

    public async Task<bool> PublishNextAsync(CancellationToken cancellationToken)
    {
        var lease = await store.TryAcquireNextAsync(cancellationToken);
        if (lease is null)
            return false;

        var error = await SendAsync(lease, cancellationToken);
        if (!await store.FinishAsync(lease, error, cancellationToken))
            logger.LogWarning("Prazo expirado antes de registrar o resultado da publicação {MessageId}.", lease.MessageId);
        else if (error is not null)
            logger.LogWarning("Publicação SQS falhou para {MessageId} na tentativa {Attempt}. Motivo {Reason}.",
                lease.MessageId, lease.Attempt, error);
        return true;
    }

    private async Task<string?> SendAsync(OutboxLease lease, CancellationToken cancellationToken)
    {
        if (!destinations.QueueNames.TryGetValue(lease.Destination, out var name))
            return "DestinoSqsNaoConfigurado";

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SendTimeout);
        try
        {
            var queue = await sqs.GetQueueUrlAsync(new GetQueueUrlRequest { QueueName = name }, timeout.Token);
            if (string.IsNullOrWhiteSpace(queue.QueueUrl))
                return "SqsSemUrlDeDestino";

            var response = await sqs.SendMessageAsync(new SendMessageRequest
            {
                QueueUrl = queue.QueueUrl,
                MessageBody = lease.Body
            }, timeout.Token);
            return string.IsNullOrWhiteSpace(response.MessageId) ? "SqsSemConfirmacao" : null;
        }
        catch (AmazonServiceException exception) when (!cancellationToken.IsCancellationRequested)
        {
            return string.IsNullOrWhiteSpace(exception.ErrorCode) ? exception.GetType().Name : exception.ErrorCode;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is OperationCanceledException or AmazonClientException or HttpRequestException)
        {
            return exception is OperationCanceledException ? "SqsTimeout" : exception.GetType().Name;
        }
    }
}
