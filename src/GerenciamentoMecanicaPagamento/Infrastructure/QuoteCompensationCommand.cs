using Amazon.Runtime;
using GerenciamentoMecanicaPagamento.Application;

namespace GerenciamentoMecanicaPagamento.Infrastructure;

internal static class QuoteCompensationCommand
{
    internal static async Task<int> RunAsync(string[] args, IServiceProvider services)
    {
        if (args is not ["--compensate-quote", var rawOrderId, var rawOperationId] ||
            !Guid.TryParseExact(rawOrderId, "D", out var orderId) || orderId == Guid.Empty ||
            !Guid.TryParseExact(rawOperationId, "D", out var operationId) || operationId == Guid.Empty)
        {
            Console.Error.WriteLine("Informe order_id e operation_id no formato UUID após --compensate-quote.");
            return 2;
        }

        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var quotes = services.GetRequiredService<IQuoteStore>();
            var clock = services.GetRequiredService<TimeProvider>();
            var result = await quotes.TryCloseIssueAsync(orderId, operationId, clock.GetUtcNow(), budget.Token);
            if (result is null)
            {
                Console.Error.WriteLine($"A operação {operationId:D} da OS {orderId:D} não tem uma emissão pendente elegível.");
                return 1;
            }

            services.GetService<ILoggerFactory>()?.CreateLogger(nameof(QuoteCompensationCommand)).LogInformation(
                "Emissão encerrada. OS {order_id}, operação {operation_id}, versão {quote_version}, mensagem {message_id}, resultado {outcome}.",
                orderId, operationId, result.Request.QuoteVersion, result.MessageId, "compensation_recorded");
            Console.WriteLine($"Emissão da OS {orderId:D}, versão {result.Request.QuoteVersion}, operação {operationId:D} encerrada. Mensagem {result.MessageId:D} registrada na outbox.");
            return 0;
        }
        catch (Exception error) when (error is AmazonServiceException or AmazonClientException
            or InvalidOperationException or OperationCanceledException)
        {
            Console.Error.WriteLine($"Não foi possível confirmar o encerramento da operação {operationId:D} da OS {orderId:D}. Tipo {error.GetType().Name}.");
            return 1;
        }
    }
}
