namespace GerenciamentoMecanicaPagamento.Infrastructure.Observability;

internal interface IQuoteWaitReader
{
    Task<QuoteWaitSnapshot> ReadAsync(CancellationToken cancellationToken);
}

internal sealed class QuoteWaitWorker(IQuoteWaitReader reader, QuoteWaitTelemetry telemetry, TimeProvider clock)
    : BackgroundService
{
    internal async Task RefreshAsync(CancellationToken stoppingToken)
    {
        if (!telemetry.HasWaitingObservers) return;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            budget.CancelAfter(TimeSpan.FromSeconds(3));
            var snapshot = await reader.ReadAsync(budget.Token);
            telemetry.Publish(snapshot);
        }
        catch (Exception) when (!stoppingToken.IsCancellationRequested)
        {
            telemetry.RecordFailure("collect_waiting");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await RefreshAsync(stoppingToken);
                await Task.Delay(TimeSpan.FromSeconds(30), clock, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The worker is stopping; cancellation of the delay or refresh is expected.
        }
    }
}
