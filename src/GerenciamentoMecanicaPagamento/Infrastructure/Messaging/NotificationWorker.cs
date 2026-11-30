using Amazon.Runtime;
using GerenciamentoMecanicaPagamento.Application;

namespace GerenciamentoMecanicaPagamento.Infrastructure.Messaging;

internal static class NotificationRegistration
{
    internal static void AddNotificationWorker(this IServiceCollection services, IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("Notifications:Enabled"))
            return;

        services.AddScoped<NotificationProcessor>();
        services.AddHostedService<NotificationWorker>();
    }

    internal static async Task<int> ResumeAsync(string[] args, IServiceProvider services)
    {
        if (args is not [_, var key] || string.IsNullOrWhiteSpace(key))
        {
            Console.Error.WriteLine("Informe a event_key após --resume-notification.");
            return 2;
        }

        if (!await services.GetRequiredService<IIntegrationEventStore>().TryResumeAsync(key))
        {
            Console.Error.WriteLine("A event_key não corresponde a uma notificação FAILED.");
            return 1;
        }

        Console.WriteLine("Notificação reagendada.");
        return 0;
    }
}

internal sealed class NotificationWorker(IIntegrationEventStore events, IServiceScopeFactory scopes, TimeProvider clock,
    ILogger<NotificationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var processor = scope.ServiceProvider.GetRequiredService<NotificationProcessor>();
                foreach (var key in await events.FindDueAsync(20, stoppingToken))
                    await processor.ProcessAsync(key, stoppingToken);
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested &&
                error is AmazonServiceException or AmazonClientException or HttpRequestException)
            {
                logger.LogWarning("Falha no ciclo de notificações. ExceptionType: {ExceptionType}", error.GetType().Name);
            }

            await Task.Delay(TimeSpan.FromSeconds(2), clock, stoppingToken);
        }
    }
}
