using System.Text.Json;

namespace GerenciamentoMecanicaPagamento.Infrastructure.Messaging;

public sealed record SqsMessageEnvelope(Guid MessageId, string MessageType, int SchemaVersion, Guid OrderId);

// The receiving worker can report these two fields and leave the message eligible for retry.
public sealed class UnsupportedSqsSchemaVersionException(string messageType, int schemaVersion)
    : Exception("Versão de contrato SQS desconhecida.")
{
    public string MessageType { get; } = messageType;
    public int SchemaVersion { get; } = schemaVersion;
}

internal static class SqsContract
{
    public static T Read<T>(string body, Func<int, Func<SqsMessageEnvelope, JsonElement, T>?> decoderFor)
    {
        using var json = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 32 });
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("O corpo da mensagem SQS deve ser um objeto.");

        var type = String(root, "message_type");
        var version = PositiveInt(root, "schema_version");
        var decode = decoderFor(version) ?? throw new UnsupportedSqsSchemaVersionException(type, version);
        var envelope = new SqsMessageEnvelope(Uuid(root, "message_id"), type, version, Uuid(root, "order_id"));
        return decode(envelope, root);
    }

    public static Guid Uuid(JsonElement body, string field) =>
        Guid.TryParseExact(String(body, field), "D", out var id) && id != Guid.Empty
            ? id
            : throw Invalid(field);

    public static int PositiveInt(JsonElement body, string field) =>
        body.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out var number) && number > 0 ? number : throw Invalid(field);

    private static string String(JsonElement body, string field) =>
        body.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String &&
            value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text : throw Invalid(field);

    private static JsonException Invalid(string field) => new($"Campo \"{field}\" ausente ou inválido na mensagem SQS.");
}
