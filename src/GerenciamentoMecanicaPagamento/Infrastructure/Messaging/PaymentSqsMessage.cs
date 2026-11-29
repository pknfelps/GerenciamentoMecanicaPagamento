using System.Text.Json;
using GerenciamentoMecanicaPagamento.Application;

namespace GerenciamentoMecanicaPagamento.Infrastructure.Messaging;

public abstract record PaymentSqsMessage(SqsMessageEnvelope Envelope)
{
    public sealed record GenerateQuote(SqsMessageEnvelope Envelope, IssueQuoteRequest Request) : PaymentSqsMessage(Envelope);
    public sealed record ReservationCompleted(SqsMessageEnvelope Envelope, StartChargeRequest Request) : PaymentSqsMessage(Envelope);

    public static PaymentSqsMessage Read(string body) =>
        SqsContract.Read<PaymentSqsMessage>(body, version => version == 1 ? ReadV1 : null);

    private static PaymentSqsMessage ReadV1(SqsMessageEnvelope envelope, JsonElement payload)
    {
        var quoteVersion = SqsContract.PositiveInt(payload, "quote_version");
        return envelope.MessageType switch
        {
            "GenerateQuote" => new GenerateQuote(envelope, new(envelope.OrderId, quoteVersion, SqsContract.Uuid(payload, "operation_id"))),
            "ReservationCompleted" => new ReservationCompleted(envelope, new(envelope.OrderId, quoteVersion,
                SqsContract.Uuid(payload, "lock_operation_id"))),
            _ => throw new JsonException("Tipo de mensagem SQS sem consumidor em Pagamento.")
        };
    }
}
