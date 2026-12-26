using GerenciamentoMecanica.Observability;
using Amazon;
using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Text.Json;

namespace GerenciamentoMecanicaPagamento.Infrastructure.Messaging;

internal interface IInboxHandler
{
    Task<bool> HandleAsync(string body, CancellationToken cancellationToken);
}

internal sealed record InboxQueue(string Name);

internal static class InboxRegistration
{
    public static void AddInbox(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection("Inbox");
        if (!settings.GetValue<bool>("Enabled"))
            return;

        var name = settings["QueueName"];
        var region = settings["Region"];
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(region))
            throw new InvalidOperationException("Configure Inbox:QueueName e Inbox:Region.");
        if (configuration.GetValue<bool>("Outbox:Enabled") && configuration["Outbox:Region"] != region)
            throw new InvalidOperationException("Inbox e Outbox devem usar a mesma região SQS.");

        services.TryAddSingleton<IAmazonSQS>(_ => new AmazonSQSClient(new AmazonSQSConfig
        {
            RegionEndpoint = RegionEndpoint.GetBySystemName(region),
            MaxErrorRetry = 0
        }));
        services.AddSingleton(new InboxQueue(name));
        services.AddScoped<IInboxHandler, PaymentInboxHandler>();
        services.AddHostedService<SqsInbox>();
    }
}

internal sealed class SqsInbox(IAmazonSQS sqs, InboxQueue queue, IServiceScopeFactory scopes,
    ILogger<SqsInbox> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string? url = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (url is null)
                {
                    using var lookup = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    lookup.CancelAfter(TimeSpan.FromSeconds(10));
                    url = (await sqs.GetQueueUrlAsync(new GetQueueUrlRequest { QueueName = queue.Name }, lookup.Token)).QueueUrl;
                    if (string.IsNullOrWhiteSpace(url))
                        throw new InvalidOperationException("A fila SQS não retornou uma URL.");
                }
                await PollOnceAsync(url, 20, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                logger.LogWarning("Falha consultando a fila {Queue}. Tipo: {ErrorType}", queue.Name, error.GetType().Name);
                url = null;
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
        }
    }

    internal async Task<bool> PollOnceAsync(string url, int waitSeconds, CancellationToken cancellationToken)
    {
        using var polling = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        polling.CancelAfter(TimeSpan.FromSeconds(waitSeconds + 5));
        var response = await sqs.ReceiveMessageAsync(new ReceiveMessageRequest
        {
            QueueUrl = url, MaxNumberOfMessages = 1, WaitTimeSeconds = waitSeconds,
            MessageSystemAttributeNames = ["ApproximateReceiveCount"],
            MessageAttributeNames = ["traceparent"]
        }, polling.Token);
        if (response.Messages is not { Count: > 0 })
            return false;

        var message = response.Messages[0];
        var attribute = message.MessageAttributes?.GetValueOrDefault("traceparent");
        using var activity = InboxTelemetry.Start(attribute?.DataType == "String" ? attribute.StringValue : null, message.MessageId);
        var outcome = "failed";
        using var delivery = logger.BeginScope(new Dictionary<string, object?>
        {
            ["sqs_message_id"] = message.MessageId,
            ["receive_count"] = int.TryParse(message.Attributes?.GetValueOrDefault("ApproximateReceiveCount"), out var count)
                ? count : null
        });
        using var processing = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        processing.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var acknowledged = await scope.ServiceProvider.GetRequiredService<IInboxHandler>().HandleAsync(message.Body, processing.Token);
            if (acknowledged)
            {
                await sqs.DeleteMessageAsync(new DeleteMessageRequest
                {
                    QueueUrl = url, ReceiptHandle = message.ReceiptHandle
                }, processing.Token);
            }
            outcome = acknowledged ? "acknowledged" : "retry";
        }
        catch (UnsupportedSqsSchemaVersionException error)
        {
            logger.LogWarning("Versão SQS desconhecida. Tipo: {MessageType}. Versão: {SchemaVersion}.",
                error.MessageType, error.SchemaVersion);
        }
        catch (JsonException)
        {
            logger.LogWarning("Mensagem inválida na fila {Queue}. Identificador SQS: {SqsId}.", queue.Name, message.MessageId);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Falha processando a fila {Queue}. Identificador SQS: {SqsId}. Tipo: {ErrorType}.",
                queue.Name, message.MessageId, error.GetType().Name);
        }
        finally
        {
            InboxTelemetry.Finish(activity, cancellationToken.IsCancellationRequested ? "cancelled" : outcome);
        }
        return true;
    }
}
