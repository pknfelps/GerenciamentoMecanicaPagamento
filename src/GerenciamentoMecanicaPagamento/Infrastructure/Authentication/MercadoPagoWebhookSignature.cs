using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace GerenciamentoMecanicaPagamento.Infrastructure.Authentication;

internal enum MercadoPagoWebhookSignatureRejection
{
    None,
    InvalidDataId,
    InvalidRequestIdHeader,
    InvalidSignatureHeader,
    InvalidSignatureFormat,
    SignatureMismatch
}

internal sealed record MercadoPagoWebhookSignature(string ResourceId, string RequestId, string Timestamp, byte[] Digest)
{
    internal const string RequestIdHeader = "x-request-id";
    internal const string SignatureHeader = "x-signature";

    internal static (MercadoPagoWebhookSignature? Signature, MercadoPagoWebhookSignatureRejection Rejection) Read(HttpRequest request)
    {
        var ids = request.Query["data.id"];
        if (ids.Count != 1 || ids[0] is not { } resourceId || !IsKeyPart(resourceId))
            return (null, MercadoPagoWebhookSignatureRejection.InvalidDataId);

        var requestIds = request.Headers[RequestIdHeader];
        if (requestIds.Count != 1 || requestIds[0] is not { } requestId || !IsKeyPart(requestId))
            return (null, MercadoPagoWebhookSignatureRejection.InvalidRequestIdHeader);

        var headers = request.Headers[SignatureHeader];
        if (headers.Count != 1 || headers[0] is not { Length: > 0 and <= 512 } header)
            return (null, MercadoPagoWebhookSignatureRejection.InvalidSignatureHeader);

        string? timestamp = null;
        string? hex = null;
        foreach (var part in header.Split(','))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0)
                return (null, MercadoPagoWebhookSignatureRejection.InvalidSignatureFormat);
            var name = part[..separator].Trim();
            var value = part[(separator + 1)..].Trim();
            switch (name)
            {
                case "ts" when timestamp is null:
                    timestamp = value;
                    break;
                case "v1" when hex is null:
                    hex = value;
                    break;
                case "ts" or "v1":
                    return (null, MercadoPagoWebhookSignatureRejection.InvalidSignatureFormat);
            }
        }

        if (hex is not { Length: 64 } || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var unix)
            || unix <= 0)
            return (null, MercadoPagoWebhookSignatureRejection.InvalidSignatureFormat);
        try
        {
            return (new(resourceId, requestId, timestamp!, Convert.FromHexString(hex)), MercadoPagoWebhookSignatureRejection.None);
        }
        catch (FormatException)
        {
            return (null, MercadoPagoWebhookSignatureRejection.InvalidSignatureFormat);
        }
    }

    internal bool Matches(string secret)
    {
        // Order notifications sign data.id in lowercase; keep the original ID for reconciliation.
        var manifest = $"id:{ResourceId.ToLowerInvariant()};request-id:{RequestId};ts:{Timestamp};";
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(manifest));
        return CryptographicOperations.FixedTimeEquals(expected, Digest);
    }

    internal static bool IsKeyPart(string? value) =>
        value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
}
