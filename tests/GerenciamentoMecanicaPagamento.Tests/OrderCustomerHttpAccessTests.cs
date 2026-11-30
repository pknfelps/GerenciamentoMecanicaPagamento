using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Infrastructure;
using System.Net;
using System.Text;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed class OrderCustomerHttpAccessTests
{
    private static readonly Guid Order = Guid.Parse("da8068fb-573e-433a-be60-bb94366ed917");
    private static readonly Guid Customer = Guid.Parse("39e158c7-4642-405b-af67-b38606faedf1");

    [TestCase("Active", OrderCustomerAccess.Allowed)]
    [TestCase("Inactive", OrderCustomerAccess.Inactive)]
    [TestCase("missing", OrderCustomerAccess.NotFound)]
    public async Task ChecksOwnershipAndThenAttendanceWithSeparateServiceAccountTokens(string status, OrderCustomerAccess expected)
    {
        var calls = new List<string>();
        using var tokens = new TokenFiles();
        var access = tokens.Create(request =>
        {
            var path = request.RequestUri!.PathAndQuery;
            calls.Add(path);
            Assert.That(request.Headers.Contains("X-Mecanica-User-Id"), Is.False);
            if (path.EndsWith("/ownership", StringComparison.Ordinal))
            {
                Assert.That(request.Headers.Authorization?.Parameter, Is.EqualTo("test-orders-token"));
                return Json($$"""{"order_id":"{{Order:D}}","customer_id":"{{Customer:D}}"}""");
            }

            Assert.That(request.Headers.Authorization?.Parameter, Is.EqualTo("test-attendance-token"));
            return status == "missing" ? Json("[]") : Json($$"""[{"id":"{{Customer:D}}","status":"{{status}}"}]""");
        });

        Assert.That(await access.CheckAsync(Order, Customer, CancellationToken.None), Is.EqualTo(expected));
        Assert.That(calls, Is.EqualTo(new[] { $"/internal/orders/{Order:D}/ownership", $"/Customers?id={Customer:D}" }));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task MissingOrForeignOrderReturnsNotFoundWithoutCallingAttendance(bool missing)
    {
        var calls = 0;
        using var tokens = new TokenFiles();
        var access = tokens.Create(request =>
        {
            calls++;
            Assert.That(request.RequestUri!.AbsolutePath, Does.EndWith("/ownership"));
            return missing ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : Json($$"""{"order_id":"{{Order:D}}","customer_id":"{{Guid.NewGuid():D}}"}""");
        });

        Assert.That(await access.CheckAsync(Order, Customer, CancellationToken.None), Is.EqualTo(OrderCustomerAccess.NotFound));
        Assert.That(calls, Is.EqualTo(1));
    }

    [TestCase("unavailable")]
    [TestCase("invalid-customer")]
    [TestCase("unknown-status")]
    public void AttendanceFailurePreventsAuthorization(string failure)
    {
        using var tokens = new TokenFiles();
        var access = tokens.Create(request => request.RequestUri!.AbsolutePath.EndsWith("/ownership", StringComparison.Ordinal)
            ? Json($$"""{"order_id":"{{Order:D}}","customer_id":"{{Customer:D}}"}""")
            : failure switch
            {
                "unavailable" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                "invalid-customer" => Json($$"""[{"id":"{{Guid.NewGuid():D}}","status":"Active"}]"""),
                _ => Json($$"""[{"id":"{{Customer:D}}","status":"Pending"}]""")
            });

        Assert.ThrowsAsync<HttpRequestException>(() => access.CheckAsync(Order, Customer, CancellationToken.None));
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class TokenFiles : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("payment-customer-access-");

        public IOrderCustomerAccess Create(Func<HttpRequestMessage, HttpResponseMessage> send)
        {
            var ordersToken = Path.Combine(directory.FullName, "orders");
            var attendanceToken = Path.Combine(directory.FullName, "attendance");
            File.WriteAllText(ordersToken, "test-orders-token");
            File.WriteAllText(attendanceToken, "test-attendance-token");
            return new OrderCustomerHttpAccess(new Factory(send), ordersToken, attendanceToken);
        }

        public void Dispose() => directory.Delete(recursive: true);
    }

    private sealed class Factory(Func<HttpRequestMessage, HttpResponseMessage> send) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHandler(send))
        {
            BaseAddress = new Uri("https://dependency.test/")
        };
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(send(request));
    }
}
