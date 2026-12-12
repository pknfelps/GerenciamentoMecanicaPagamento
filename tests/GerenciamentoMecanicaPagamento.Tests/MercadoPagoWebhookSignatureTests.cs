using GerenciamentoMecanicaPagamento.Infrastructure.Authentication;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed class MercadoPagoWebhookSignatureTests
{
    private const string Secret = "synthetic-webhook-signing-key";
    private const string ResourceId = "ORDTST01M9NZV36EQZ6XB7HJR6KG4JRK";
    private const string RequestId = "B374A156-BB56-4019-AEB4-A196742DB1E7";
    private const string Timestamp = "1797111354";
    // Fixed HMAC-SHA256 vectors use lowercase resource IDs and preserve the request ID's case.
    private const string OrderDigest = "54C99832C78347FD909DC583CC1F122E4C3B43B6E9191FFCD6BEF6B72AABF874";

    [TestCase(ResourceId, OrderDigest)]
    [TestCase("ordtst01m9nzv36eqz6xb7hjr6kg4jrk", OrderDigest)]
    [TestCase("OrdTst01M9NzV36EqZ6Xb7HjR6Kg4JrK", OrderDigest)]
    [TestCase("123456", "5325B5E351E80C464749157044AB71F929AB90AC1F706E9B2BDF2622E02D4AE4")]
    public void VerifiesTheNormalizedManifestWithoutChangingTheResourceId(string resourceId, string digest)
    {
        var signature = new MercadoPagoWebhookSignature(resourceId, RequestId, Timestamp, Convert.FromHexString(digest));

        Assert.Multiple(() =>
        {
            Assert.That(signature.Matches(Secret), Is.True);
            Assert.That(signature.ResourceId, Is.EqualTo(resourceId));
        });
    }

    [TestCase("resource-id")]
    [TestCase("request-id-casing")]
    [TestCase("timestamp")]
    [TestCase("secret")]
    public void RejectsChangesToOtherSignedValues(string changedField)
    {
        var signature = new MercadoPagoWebhookSignature(ResourceId, RequestId, Timestamp, Convert.FromHexString(OrderDigest));
        signature = changedField switch
        {
            "resource-id" => signature with { ResourceId = ResourceId + "1" },
            "request-id-casing" => signature with { RequestId = RequestId.ToLowerInvariant() },
            "timestamp" => signature with { Timestamp = "1797111355" },
            _ => signature
        };

        Assert.That(signature.Matches(changedField == "secret" ? "another-fake-key" : Secret), Is.False);
    }
}
