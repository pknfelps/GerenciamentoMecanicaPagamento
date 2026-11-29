using System.Text.Json;
using System.Text.Json.Nodes;
using GerenciamentoMecanicaPagamento.Infrastructure.Messaging;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed class PaymentSqsContractTests
{
    private static readonly Guid Order = Guid.Parse("21212121-2121-4121-8121-212121212121");
    private static readonly Guid Operation = Guid.Parse("31313131-3131-4131-8131-313131313131");

    [TestCase("GenerateQuote")]
    [TestCase("ReservationCompleted")]
    public void ReadsV1FromTheProducerAndIgnoresAdditionalFields(string type)
    {
        var input = JsonNode.Parse(Example(type))!.AsObject();
        input["future_field"] = new JsonObject { ["flag"] = true };
        var received = PaymentSqsMessage.Read(input.ToJsonString());
        Assert.That(received.Envelope.MessageId, Is.EqualTo(input["message_id"]!.GetValue<Guid>()));
        Assert.That(received.Envelope.OrderId, Is.EqualTo(Order));
        Assert.That(received.Envelope.MessageType, Is.EqualTo(type));
        Assert.That(received.Envelope.SchemaVersion, Is.EqualTo(1));
        switch (received)
        {
            case PaymentSqsMessage.GenerateQuote quote:
                Assert.That(type, Is.EqualTo("GenerateQuote"));
                Assert.That(quote.Request, Is.EqualTo(new GerenciamentoMecanicaPagamento.Application.IssueQuoteRequest(Order, 2, Operation)));
                break;
            case PaymentSqsMessage.ReservationCompleted charge:
                Assert.That(type, Is.EqualTo("ReservationCompleted"));
                Assert.That(charge.Request, Is.EqualTo(new GerenciamentoMecanicaPagamento.Application.StartChargeRequest(Order, 2, Operation)));
                break;
            default:
                Assert.Fail("Nenhum contrato reconhecido.");
                break;
        }
    }

    [Test]
    public void ReportsUnknownVersionBeforeReadingItsBusinessPayload()
    {
        var body = JsonNode.Parse(Example("GenerateQuote"))!.AsObject();
        body["schema_version"] = 2;
        body.Remove("operation_id");
        var error = Assert.Throws<UnsupportedSqsSchemaVersionException>(() => PaymentSqsMessage.Read(body.ToJsonString()));
        Assert.That(error!.MessageType, Is.EqualTo("GenerateQuote"));
        Assert.That(error.SchemaVersion, Is.EqualTo(2));
    }

    [TestCase("message_id")]
    [TestCase("order_id")]
    [TestCase("schema_version")]
    [TestCase("operation_id")]
    public void RejectsMissingRequiredFields(string field)
    {
        var body = JsonNode.Parse(Example("GenerateQuote"))!.AsObject();
        body.Remove(field);
        Assert.Throws<JsonException>(() => PaymentSqsMessage.Read(body.ToJsonString()));
    }

    [Test]
    public void RejectsDuplicateEnvelopeFieldsAndEmptyIds()
    {
        var original = Example("GenerateQuote");
        var duplicate = original.Insert(1, "\"schema_version\":2,");
        Assert.Throws<JsonException>(() => PaymentSqsMessage.Read(duplicate));

        var emptyId = JsonNode.Parse(original)!.AsObject();
        emptyId["order_id"] = Guid.Empty.ToString("D");
        Assert.Throws<JsonException>(() => PaymentSqsMessage.Read(emptyId.ToJsonString()));
    }

    private static string Example(string type) => type switch
    {
        "GenerateQuote" => """{"message_id":"00000001-1111-4111-8111-111111111111","message_type":"GenerateQuote","schema_version":1,"order_id":"21212121-2121-4121-8121-212121212121","operation_id":"31313131-3131-4131-8131-313131313131","quote_version":2}""",
        "ReservationCompleted" => """{"message_id":"00000006-1111-4111-8111-111111111111","message_type":"ReservationCompleted","schema_version":1,"order_id":"21212121-2121-4121-8121-212121212121","quote_version":2,"lock_operation_id":"31313131-3131-4131-8131-313131313131"}""",
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };
}
