using System.Globalization;
using Amazon.DynamoDBv2.Model;

namespace GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

internal static class DynamoDbAttributes
{
    public static AttributeValue Text(string value) => new() { S = value };
    public static AttributeValue Id(Guid value) => Text(value.ToString("D"));
    public static AttributeValue Number(decimal value) => new() { N = value.ToString(CultureInfo.InvariantCulture) };
    public static AttributeValue Timestamp(DateTimeOffset value) =>
        Text(value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));

    public static Guid ReadId(AttributeValue value) => Guid.ParseExact(value.S, "D");
    public static int ReadInteger(AttributeValue value) => int.Parse(value.N, CultureInfo.InvariantCulture);
    public static decimal ReadNumber(AttributeValue value) =>
        decimal.Parse(value.N, NumberStyles.Float, CultureInfo.InvariantCulture);
    public static DateTimeOffset ReadTimestamp(AttributeValue value) =>
        DateTimeOffset.Parse(value.S, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
