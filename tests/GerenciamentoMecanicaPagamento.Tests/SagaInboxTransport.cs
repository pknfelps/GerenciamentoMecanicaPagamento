using Amazon.Runtime;
using Amazon.Runtime.CredentialManagement;
using Amazon.SQS;
using Amazon.SQS.Model;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace GerenciamentoMecanicaPagamento.Tests;

internal sealed class SagaInboxTransport(SagaInboxTransport.SqsClient sqs, X509Certificate2 ca,
    string queueUrl, string dlqUrl, string dlqArn, string originalVisibility) : IAsyncDisposable
{
    public SqsClient Client => sqs;
    public string QueueUrl => queueUrl;

    public static async Task<SagaInboxTransport> OpenAsync(string consumer)
    {
        var manifest = Environment.GetEnvironmentVariable("SAGA_SQS_TEST_MANIFEST");
        if (string.IsNullOrWhiteSpace(manifest))
            Assert.Ignore("Defina SAGA_SQS_TEST_MANIFEST com o perfil local da Saga.");

        using var data = JsonDocument.Parse(await File.ReadAllTextAsync(manifest!));
        var profile = data.RootElement;
        var endpoint = new Uri(profile.GetProperty("endpoint").GetString()!);
        Assert.That(endpoint.GetLeftPart(UriPartial.Authority), Is.EqualTo("https://127.0.0.1:9297"));
        var credentials = new CredentialProfileStoreChain(profile.GetProperty("credentials_file").GetString());
        Assert.That(credentials.TryGetAWSCredentials("default", out var localCredentials), Is.True);
        var queue = profile.GetProperty("queues").GetProperty(consumer);
        var url = LocalUrl(queue.GetProperty("queue_url").GetString()!, endpoint);
        var dead = LocalUrl(queue.GetProperty("dlq_url").GetString()!, endpoint);
        var arn = queue.GetProperty("dlq_arn").GetString()!;
        Assert.That(arn, Does.StartWith("arn:aws:sqs:us-east-1:000000000000:"));

        var ca = X509CertificateLoader.LoadCertificateFromFile(profile.GetProperty("ca_bundle").GetString()!);
        var client = new SqsClient(localCredentials, new AmazonSQSConfig
        {
            ServiceURL = endpoint.AbsoluteUri,
            AuthenticationRegion = profile.GetProperty("region").GetString(),
            MaxErrorRetry = 0,
            HttpClientFactory = new LoopbackCertificateFactory(ca)
        });
        try
        {
            var attrs = await client.GetQueueAttributesAsync(url, ["VisibilityTimeout"]);
            var previous = attrs.Attributes["VisibilityTimeout"];
            await client.SetQueueAttributesAsync(url, new() { ["VisibilityTimeout"] = "0" });
            return new(client, ca, url, dead, arn, previous);
        }
        catch
        {
            client.Dispose();
            ca.Dispose();
            throw;
        }
    }

    public Task SendAsync(string body) => sqs.SendMessageAsync(queueUrl, body);

    public async Task VerifyRedriveAsync(string body, Guid businessId, Func<Task<bool>> poll)
    {
        sqs.FailDelete = true;
        try
        {
            await SendAsync(body);
            for (var attempt = 1; attempt <= 5; attempt++)
                Assert.That(await poll(), Is.True, $"Recebimento {attempt}");
            Assert.That(await poll(), Is.False);
        }
        finally
        {
            sqs.FailDelete = false;
        }

        var dead = await ReceiveAsync(dlqUrl);
        Assert.That(dead, Is.Not.Null);
        using (var payload = JsonDocument.Parse(dead!.Body))
            Assert.That(payload.RootElement.GetProperty("message_id").GetGuid(), Is.EqualTo(businessId));

        await sqs.StartMessageMoveTaskAsync(new StartMessageMoveTaskRequest
        {
            SourceArn = dlqArn, MaxNumberOfMessagesPerSecond = 1
        });
        Message? redriven = null;
        for (var attempt = 0; attempt < 10 && redriven is null; attempt++)
            redriven = await ReceiveAsync(queueUrl);
        Assert.That(redriven, Is.Not.Null);
        using (var payload = JsonDocument.Parse(redriven!.Body))
            Assert.That(payload.RootElement.GetProperty("message_id").GetGuid(), Is.EqualTo(businessId));
        Assert.That(await poll(), Is.True);
        Assert.That(await poll(), Is.False);
        Assert.That(await ReceiveAsync(dlqUrl), Is.Null);
    }

    private async Task<Message?> ReceiveAsync(string url) =>
        (await sqs.ReceiveMessageAsync(new ReceiveMessageRequest
        {
            QueueUrl = url, WaitTimeSeconds = 1, VisibilityTimeout = 0, MaxNumberOfMessages = 1
        })).Messages?.SingleOrDefault();

    public async ValueTask DisposeAsync()
    {
        try
        {
            await sqs.SetQueueAttributesAsync(queueUrl, new() { ["VisibilityTimeout"] = originalVisibility });
        }
        finally
        {
            sqs.Dispose();
            ca.Dispose();
        }
    }

    private static string LocalUrl(string value, Uri endpoint)
    {
        var uri = new Uri(value);
        Assert.That(uri.GetLeftPart(UriPartial.Authority), Is.EqualTo(endpoint.GetLeftPart(UriPartial.Authority)));
        Assert.That(uri.AbsolutePath, Does.StartWith("/000000000000/"));
        return uri.AbsoluteUri;
    }

    internal sealed class SqsClient(AWSCredentials credentials, AmazonSQSConfig config) : AmazonSQSClient(credentials, config)
    {
        public bool FailDelete { get; set; }

        public override Task<DeleteMessageResponse> DeleteMessageAsync(DeleteMessageRequest request,
            CancellationToken cancellationToken = default) =>
            FailDelete ? Task.FromException<DeleteMessageResponse>(new HttpRequestException("Falha simulada na confirmação."))
                : base.DeleteMessageAsync(request, cancellationToken);
    }

    private sealed class LoopbackCertificateFactory(X509Certificate2 root) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (request, certificate, _, errors) =>
            {
                if (request.RequestUri is not { Scheme: "https", Host: "127.0.0.1" } || certificate is null ||
                    (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
                    return false;

                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(root);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.ApplicationPolicy.Add(new("1.3.6.1.5.5.7.3.1"));
                return chain.Build(certificate);
            }
        });
    }
}
