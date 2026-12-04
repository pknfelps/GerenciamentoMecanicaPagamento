using System.Text.Json;
using Amazon.DynamoDBv2.Model;
using GerenciamentoMecanicaPagamento.Domain;
using static GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb.DynamoDbAttributes;
using DbItem = System.Collections.Generic.Dictionary<string, Amazon.DynamoDBv2.Model.AttributeValue>;

namespace GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;

internal readonly record struct Versioned<T>(T Value, int Revision) where T : class;
internal sealed record OrderChargeState(Guid InitialChargeId, Guid CurrentChargeId);

internal static class FinancialDocuments
{
    public static DbItem ChargeKey(Guid chargeId) => new() { ["charge_id"] = Id(chargeId) };
    public static DbItem OrderKey(Guid orderId) => new() { ["order_id"] = Id(orderId) };
    public static DbItem PaymentKey(Guid chargeId, string providerPaymentId) =>
        new() { ["charge_id"] = Id(chargeId), ["provider_payment_id"] = Text(providerPaymentId) };

    public static DbItem WriteCharge(Charge charge, int revision)
    {
        var provider = new DbItem { ["name"] = Text(charge.Provider.Name) };
        Add(provider, "resource_id", charge.Provider.ResourceId);
        Add(provider, "external_pos_id", charge.Provider.ExternalPosId);
        Add(provider, "creation_requested_at", charge.Provider.CreationRequestedAt);
        var item = new DbItem
        {
            ["charge_id"] = Id(charge.ChargeId),
            ["order_id"] = Id(charge.OrderId),
            ["quote_version"] = Number(charge.QuoteVersion),
            ["amount"] = Number(charge.Amount),
            ["currency"] = Text(charge.Currency),
            ["status"] = Text(Status(charge.Status)),
            ["created_at"] = Timestamp(charge.CreatedAt),
            ["updated_at"] = Timestamp(charge.UpdatedAt),
            ["provider"] = new() { M = provider },
            ["revision"] = Number(revision)
        };
        Add(item, "expires_at", charge.ExpiresAt);
        Add(item, "paid_at", charge.PaidAt);
        Add(item, "confirmed_payment_id", charge.ConfirmedPaymentId);
        Add(item, "qr_data", charge.QrData);
        Add(item, "creation_failure_code", charge.CreationFailureCode);
        if (charge.ReplacesChargeId is { } replaces)
            item["replaces_charge_id"] = Id(replaces);
        if (charge.Refund is { } refund)
        {
            var fields = new DbItem
            {
                ["operation_id"] = Id(refund.OperationId),
                ["provider_payment_id"] = Text(refund.ProviderPaymentId),
                ["amount"] = Number(refund.Amount),
                ["requested_at"] = Timestamp(refund.RequestedAt)
            };
            Add(fields, "provider_refund_id", refund.ProviderRefundId);
            Add(fields, "confirmed_at", refund.ConfirmedAt);
            item["refund"] = new() { M = fields };
        }
        return item;
    }

    public static Versioned<Charge> ReadCharge(DbItem item)
    {
        var provider = item["provider"].M;
        var charge = new Charge(ReadId(item["charge_id"]), ReadId(item["order_id"]), ReadInteger(item["quote_version"]),
            ReadNumber(item["amount"]), item["currency"].S, ReadStatus<ChargeStatus>(item["status"]),
            ReadTimestamp(item["created_at"]), ReadTimestamp(item["updated_at"]),
            new(provider["name"].S, OptionalText(provider, "resource_id"), OptionalText(provider, "external_pos_id"),
                OptionalTimestamp(provider, "creation_requested_at")), OptionalTimestamp(item, "expires_at"),
            OptionalTimestamp(item, "paid_at"), OptionalText(item, "confirmed_payment_id"),
            item.TryGetValue("replaces_charge_id", out var replaces) ? ReadId(replaces) : null,
            OptionalText(item, "qr_data"), OptionalText(item, "creation_failure_code"),
            item.TryGetValue("refund", out var refund) ? ReadRefund(refund.M) : null);
        return new(charge, ReadInteger(item["revision"]));
    }

    public static DbItem WritePayment(Payment payment, int revision)
    {
        var provider = new DbItem { ["name"] = Text(payment.Provider.Name), ["status"] = Text(payment.Provider.Status) };
        Add(provider, "status_detail", payment.Provider.StatusDetail);
        var item = new DbItem
        {
            ["charge_id"] = Id(payment.ChargeId),
            ["provider_payment_id"] = Text(payment.ProviderPaymentId),
            ["amount"] = Number(payment.Amount),
            ["currency"] = Text(payment.Currency),
            ["status"] = Text(Status(payment.Status)),
            ["created_at"] = Timestamp(payment.CreatedAt),
            ["updated_at"] = Timestamp(payment.UpdatedAt),
            ["verified_at"] = Timestamp(payment.VerifiedAt),
            ["provider"] = new() { M = provider },
            ["revision"] = Number(revision)
        };
        Add(item, "method", payment.Method);
        Add(item, "approved_at", payment.ApprovedAt);
        Add(item, "review_reason", payment.ReviewReason);
        return item;
    }

    public static Versioned<Payment> ReadPayment(DbItem item)
    {
        var provider = item["provider"].M;
        var payment = new Payment(ReadId(item["charge_id"]), item["provider_payment_id"].S,
            ReadNumber(item["amount"]), item["currency"].S, ReadStatus<PaymentStatus>(item["status"]),
            ReadTimestamp(item["created_at"]), ReadTimestamp(item["updated_at"]), ReadTimestamp(item["verified_at"]),
            new(provider["name"].S, provider["status"].S, OptionalText(provider, "status_detail")),
            OptionalText(item, "method"), OptionalTimestamp(item, "approved_at"), OptionalText(item, "review_reason"));
        return new(payment, ReadInteger(item["revision"]));
    }

    private static ChargeRefund ReadRefund(DbItem fields) =>
        new(ReadId(fields["operation_id"]), fields["provider_payment_id"].S, ReadNumber(fields["amount"]),
            ReadTimestamp(fields["requested_at"]), OptionalText(fields, "provider_refund_id"), OptionalTimestamp(fields, "confirmed_at"));

    private static string Status<T>(T status) where T : struct, Enum =>
        JsonNamingPolicy.SnakeCaseUpper.ConvertName(status.ToString());

    private static T ReadStatus<T>(AttributeValue value) where T : struct, Enum =>
        Enum.TryParse<T>(value.S.Replace("_", ""), true, out var status) && Enum.IsDefined(status) && Status(status) == value.S
            ? status
            : throw new InvalidOperationException($"Estado desconhecido: {value.S}.");

    private static string? OptionalText(DbItem item, string field) => item.GetValueOrDefault(field)?.S;

    private static DateTimeOffset? OptionalTimestamp(DbItem item, string field) =>
        item.TryGetValue(field, out var value) ? ReadTimestamp(value) : null;

    private static void Add(DbItem item, string field, string? value)
    {
        if (value is not null)
            item[field] = Text(value);
    }

    private static void Add(DbItem item, string field, DateTimeOffset? value)
    {
        if (value is { } timestamp)
            item[field] = Timestamp(timestamp);
    }
}
