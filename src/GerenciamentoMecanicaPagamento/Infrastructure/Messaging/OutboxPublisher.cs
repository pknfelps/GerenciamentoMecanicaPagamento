using GerenciamentoMecanica.Observability;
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

        using var activity = OutboxTelemetry.StartAttempt(lease.TraceParent, lease.MessageId, lease.OrderId, lease.Attempt);
        try
        {
            var error = await SendAsync(lease, cancellationToken);
            var saved = await store.FinishAsync(lease, error, cancellationToken);
            var outcome = !saved ? "lease_expired" : error is null ? "PUBLISHED"
                : lease.Attempt >= DynamoDbOutboxStore.MaxAttempts ? "FAILED" : "PENDING";
            logger.Log(error is null && saved ? LogLevel.Information : LogLevel.Warning,
                "Publicação SQS {outcome}. OS {order_id}, evento {message_type}, mensagem {message_id}, tentativa {attempt}, código {error_code}.",
                outcome, lease.OrderId, lease.MessageType, lease.MessageId, lease.Attempt, error);
            OutboxTelemetry.Finish(activity, error is null && saved);
            return true;
        }
        catch
        {
            OutboxTelemetry.Finish(activity, accepted: false);
            throw;
        }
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
                MessageBody = lease.Body,
                MessageAttributes = new() { ["traceparent"] = new MessageAttributeValue { DataType = "String", StringValue = lease.TraceParent } }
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
