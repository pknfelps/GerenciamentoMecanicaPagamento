using Amazon;
using Amazon.Runtime;
using Amazon.SQS;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

namespace GerenciamentoMecanicaPagamento.Infrastructure.Messaging;

internal static class OutboxRegistration
{
    public static void AddOutbox(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection("Outbox");
        if (!settings.GetValue<bool>("Enabled"))
            return;

        var region = settings["Region"];
        if (string.IsNullOrWhiteSpace(region))
            throw new InvalidOperationException("Configure Outbox:Region para publicar mensagens.");

        var destinations = new Dictionary<string, string>();
        foreach (var consumer in new[] { "OS", "CATALOG_STOCK" })
        {
            var name = settings[$"QueueNames:{consumer}"];
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidOperationException($"Configure Outbox:QueueNames:{consumer}.");
            destinations.Add(consumer, name);
        }

        services.AddSingleton(new OutboxDestinations(destinations));
        services.AddSingleton<IAmazonSQS>(_ => new AmazonSQSClient(new AmazonSQSConfig
        {
            RegionEndpoint = RegionEndpoint.GetBySystemName(region),
            MaxErrorRetry = 0
        }));
        services.AddSingleton<OutboxPublisher>();
        services.AddHostedService<OutboxWorker>();
    }

    public static async Task<int> ResumeAsync(string[] args, IServiceProvider services)
    {
        if (args is not [_, var id] || !Guid.TryParseExact(id, "D", out var messageId) || messageId == Guid.Empty)
        {
            Console.Error.WriteLine("Informe o UUID da mensagem após --resume-outbox.");
            return 2;
        }

        if (!await services.GetRequiredService<DynamoDbOutboxStore>().ResumeAsync(messageId, CancellationToken.None))
        {
            Console.Error.WriteLine($"Não há registro FAILED para a mensagem {messageId}.");
            return 1;
        }

        Console.WriteLine($"Publicação reagendada para a mensagem {messageId}.");
        return 0;
    }
}

internal sealed class OutboxWorker(OutboxPublisher publisher, ILogger<OutboxWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await publisher.PublishNextAsync(stoppingToken))
                    continue;
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested &&
                exception is AmazonServiceException or AmazonClientException or HttpRequestException)
            {
                logger.LogError("Falha de acesso à outbox de Pagamento. ExceptionType: {ExceptionType}",
                    exception.GetType().Name);
            }

            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }
}
