using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace GerenciamentoMecanicaPagamento.Infrastructure.Authentication;

internal sealed record MercadoPagoWebhookSignature(string ResourceId, string RequestId, string Timestamp, byte[] Digest)
{
    internal static MercadoPagoWebhookSignature? Read(HttpRequest request)
    {
        var ids = request.Query["data.id"];
        var requestIds = request.Headers["x-request-id"];
        var headers = request.Headers["x-signature"];
        if (ids.Count != 1 || ids[0] is not { } resourceId || !IsKeyPart(resourceId) ||
            requestIds.Count != 1 || requestIds[0] is not { } requestId || !IsKeyPart(requestId) ||
            headers.Count != 1 || headers[0] is not { Length: > 0 and <= 512 } header)
            return null;

        string? timestamp = null;
        string? hex = null;
        foreach (var part in header.Split(','))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0)
                return null;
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
                    return null;
            }
        }

        if (hex is not { Length: 64 } || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var unix)
            || unix <= 0)
            return null;
        try
        {
            return new(resourceId, requestId, timestamp!, Convert.FromHexString(hex));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    internal bool Matches(string secret)
    {
        // The provider's .NET verifier preserves the case of the signed identifiers.
        var manifest = $"id:{ResourceId};request-id:{RequestId};ts:{Timestamp};";
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(manifest));
        return CryptographicOperations.FixedTimeEquals(expected, Digest);
    }

    internal static bool IsKeyPart(string? value) =>
        value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
}
