using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed class InternalServiceTransportTests
{
    [Test]
    public async Task RegisteredClientsTrustTheConfiguredCaForOrdersAndAttendance()
    {
        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var directory = Directory.CreateTempSubdirectory("pagamento-internal-tls-");
        var caFile = Path.Combine(directory.FullName, "ca.pem");
        var certificateFile = Path.Combine(directory.FullName, "tls.crt");
        var keyFile = Path.Combine(directory.FullName, "tls.key");
        var ordersTokenFile = Path.Combine(directory.FullName, "orders-token");
        var attendanceTokenFile = Path.Combine(directory.FullName, "attendance-token");

        try
        {
            using var caKey = RSA.Create(2048);
            using var serverKey = RSA.Create(2048);
            var now = DateTimeOffset.UtcNow;
            using var ca = CreateCa(caKey, now);
            using var serverCertificate = CreateServerCertificate(ca, serverKey, now);
            File.WriteAllText(caFile, ca.ExportCertificatePem());
            File.WriteAllText(certificateFile, serverCertificate.ExportCertificatePem());
            File.WriteAllText(keyFile, serverKey.ExportPkcs8PrivateKeyPem());
            File.WriteAllText(ordersTokenFile, "test-orders-token");
            File.WriteAllText(attendanceTokenFile, "test-attendance-token");

            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kestrel:Endpoints:Internal:Url"] = "https://127.0.0.1:0",
                ["Kestrel:Endpoints:Internal:Certificate:Path"] = certificateFile,
                ["Kestrel:Endpoints:Internal:Certificate:KeyPath"] = keyFile
            });

            await using var app = builder.Build();
            app.MapGet("/internal/orders/{id:guid}/ownership", (Guid id, HttpRequest request) =>
                id == orderId && request.Headers.Authorization == "Bearer test-orders-token"
                    ? Results.Json(new { order_id = orderId, customer_id = customerId })
                    : Results.Unauthorized());
            app.MapGet("/Customers", (Guid id, HttpRequest request) =>
                id == customerId && request.Headers.Authorization == "Bearer test-attendance-token"
                    ? Results.Json(new[] { new { id = customerId, status = "Active" } })
                    : Results.Unauthorized());
            await app.StartAsync();

            var baseUrl = new Uri(app.Urls.Single());
            using var withoutPrivateCa = new HttpClient(InternalServiceTransport.Create(new ConfigurationBuilder().Build()))
            {
                BaseAddress = baseUrl,
                Timeout = TimeSpan.FromSeconds(5)
            };
            var failure = Assert.ThrowsAsync<HttpRequestException>(async () =>
                await withoutPrivateCa.GetStringAsync($"internal/orders/{orderId:D}/ownership"));
            Assert.That(failure!.HttpRequestError, Is.EqualTo(HttpRequestError.SecureConnectionError));

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Orders:BaseUrl"] = baseUrl.AbsoluteUri,
                ["Orders:ServiceAccountTokenFile"] = ordersTokenFile,
                ["Attendance:BaseUrl"] = baseUrl.AbsoluteUri,
                ["Attendance:ServiceAccountTokenFile"] = attendanceTokenFile,
                ["InternalTls:CaFile"] = caFile
            }).Build();
            var services = new ServiceCollection();
            OrderCustomerHttpAccess.Register(services, configuration);
            using var provider = services.BuildServiceProvider();
            var access = provider.GetRequiredService<IOrderCustomerAccess>();

            Assert.That(await access.CheckAsync(orderId, customerId, CancellationToken.None),
                Is.EqualTo(OrderCustomerAccess.Allowed));
        }
        finally
        {
            File.Delete(caFile);
            File.Delete(certificateFile);
            File.Delete(keyFile);
            File.Delete(ordersTokenFile);
            File.Delete(attendanceTokenFile);
            directory.Delete();
        }
    }

    [Test]
    public void RejectsCaFileWithoutCertificates()
    {
        var caFile = Path.GetTempFileName();
        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["InternalTls:CaFile"] = caFile
            }).Build();

            var failure = Assert.Throws<InvalidOperationException>(() => InternalServiceTransport.Create(configuration));
            Assert.That(failure!.Message, Does.Contain("certificado PEM"));
        }
        finally
        {
            File.Delete(caFile);
        }
    }

    private static X509Certificate2 CreateCa(RSA key, DateTimeOffset now)
    {
        var request = new CertificateRequest("CN=Mecanica Test CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        return request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));
    }

    private static X509Certificate2 CreateServerCertificate(X509Certificate2 ca, RSA key, DateTimeOffset now)
    {
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        return request.Create(ca, now.AddMinutes(-1), now.AddHours(1), RandomNumberGenerator.GetBytes(16));
    }
}
