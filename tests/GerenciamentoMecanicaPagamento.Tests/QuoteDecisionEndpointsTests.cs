using GerenciamentoMecanica.GatewayTesting;
using Amazon.DynamoDBv2.Model;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using GerenciamentoMecanicaPagamento.Endpoints;
using GerenciamentoMecanicaPagamento.Infrastructure.Authentication;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed class QuoteDecisionEndpointsTests : DynamoDbLocalTests
{
    private const string Issuer = "quote-decisions-tests";
    private const string Audience = "payment-tests";
    private const string Key = "test-only-signing-key-for-quote-decisions-endpoints";
    private static readonly DateTimeOffset DecisionTime = new(2026, 11, 30, 14, 35, 46, TimeSpan.Zero);
    private IQuoteStore quotes = null!;

    [OneTimeSetUp]
    public void BuildStore() => quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);

    [TestCase("PATCH", "decision", """{"approved":true}""", "APPROVED", "QuoteApproved", "OS", null)]
    [TestCase("PATCH", "decision", """{"approved":false}""", "REJECTED", "QuoteRejected", "CATALOG_STOCK", null)]
    [TestCase("POST", "request-changes", """{"comment":"Reavaliar o filtro"}""", "CHANGES_REQUESTED",
        "QuoteChangesRequested", "CATALOG_STOCK", "Reavaliar o filtro")]
    [TestCase("POST", "request-changes", null, "CHANGES_REQUESTED", "QuoteChangesRequested", "CATALOG_STOCK", null)]
    public async Task PersistsDecisionAndItsEventAndReplaysTheOriginalResponse(string method, string route, string? body,
        string status, string messageType, string destination, string? comment)
    {
        var order = Guid.NewGuid();
        var customer = Guid.NewGuid();
        var issued = await IssueAsync(order, 1);
        var clock = new TestClock();
        await using var app = await StartHostAsync(order, customer, clock);
        using var http = CreateActorClient(app, customer);

        using var first = await SendAsync(http, method, Route(order, 1, route), body);
        Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var result = await first.Content.ReadFromJsonAsync<JsonElement>();
        Assert.That(result.EnumerateObject().Select(property => property.Name),
            Is.EquivalentTo(new[] { "order_id", "quote_version", "status", "decided_at" }));
        Assert.That(result.GetProperty("order_id").GetGuid(), Is.EqualTo(order));
        Assert.That(result.GetProperty("quote_version").GetInt32(), Is.EqualTo(1));
        Assert.That(result.GetProperty("status").GetString(), Is.EqualTo(status));
        Assert.That(result.GetProperty("decided_at").GetDateTimeOffset(), Is.EqualTo(DecisionTime));

        var stored = (await quotes.FindLatestAsync(order, default))!.Decision!;
        var pending = await ReadDecisionEventAsync(order);
        Assert.That(stored.CustomerId, Is.EqualTo(customer));
        Assert.That(stored.Comment, Is.EqualTo(comment));
        Assert.That(pending["destination"].S, Is.EqualTo(destination));
        Assert.That(pending["status"].S, Is.EqualTo("PENDING"));
        Assert.That(pending["message"].M["message_type"].S, Is.EqualTo(messageType));
        Assert.That(pending["message"].M.GetValueOrDefault("lock_operation_id")?.S,
            Is.EqualTo(status == "APPROVED" ? null : issued.LockOperationId.ToString("D")));

        clock.Now = DecisionTime.AddMinutes(1);
        using var replay = await SendAsync(http, method, Route(order, 1, route), body);
        Assert.That(replay.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await replay.Content.ReadAsStringAsync(), Is.EqualTo(await first.Content.ReadAsStringAsync()));
        Assert.That((await ReadDecisionEventAsync(order))["message_id"].S, Is.EqualTo(pending["message_id"].S));
    }

    [TestCase("wrong-profile", HttpStatusCode.Forbidden)]
    [TestCase("no-token", HttpStatusCode.Unauthorized)]
    [TestCase("foreign-order", HttpStatusCode.NotFound)]
    [TestCase("missing-order", HttpStatusCode.NotFound)]
    [TestCase("missing-version", HttpStatusCode.NotFound)]
    [TestCase("inactive", HttpStatusCode.Forbidden)]
    [TestCase("unavailable", HttpStatusCode.ServiceUnavailable)]
    public async Task DeniedOrUnavailableDecisionsDoNotChangeTheQuote(string failure, HttpStatusCode expected)
    {
        var order = Guid.NewGuid();
        var customer = Guid.NewGuid();
        await IssueAsync(order, 1);
        await using var app = await StartHostAsync(order, customer, new TestClock(), failure);
        using var http = CreateActorClient(app, failure == "foreign-order" ? Guid.NewGuid() : customer,
            failure == "wrong-profile" ? "Mechanic" : "Customer", failure != "no-token");

        using var response = await SendAsync(http, "PATCH",
            Route(failure == "missing-order" ? Guid.NewGuid() : order, failure == "missing-version" ? 2 : 1, "decision"),
            """{"approved":true}""");
        Assert.That(response.StatusCode, Is.EqualTo(expected));
        Assert.That((await quotes.FindLatestAsync(order, default))!.Decision, Is.Null);
    }

    [TestCase("PATCH", "decision", null)]
    [TestCase("PATCH", "decision", "{}")]
    [TestCase("PATCH", "decision", """{"approved":"false"}""")]
    [TestCase("PATCH", "decision", """{"approved":null}""")]
    [TestCase("POST", "request-changes", """{"comment":false}""")]
    public async Task MalformedInputCannotRecordARejectionOrRevision(string method, string route, string? body)
    {
        var order = Guid.NewGuid();
        var customer = Guid.NewGuid();
        await IssueAsync(order, 1);
        await using var app = await StartHostAsync(order, customer, new TestClock());
        using var http = CreateActorClient(app, customer);

        using var response = await SendAsync(http, method, Route(order, 1, route), body);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await quotes.FindLatestAsync(order, default))!.Decision, Is.Null);
    }

    [Test]
    public async Task RejectsDifferentDecisionsChangedCommentsAndOldVersions()
    {
        var order = Guid.NewGuid();
        var customer = Guid.NewGuid();
        await IssueAsync(order, 1);
        await using var app = await StartHostAsync(order, customer, new TestClock());
        using var http = CreateActorClient(app, customer);

        var revision = Route(order, 1, "request-changes");
        using var first = await SendAsync(http, "POST", revision, """{"comment":"Um"}""");
        Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var differentComment = await SendAsync(http, "POST", revision, """{"comment":"Dois"}""");
        using var differentDecision = await SendAsync(http, "PATCH", Route(order, 1, "decision"), """{"approved":false}""");
        Assert.That(differentComment.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That(differentDecision.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));

        await IssueAsync(order, 2, previous: 1);
        using var old = await SendAsync(http, "POST", revision, """{"comment":"Um"}""");
        Assert.That(old.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That((await quotes.FindLatestAsync(order, default))!.Decision, Is.Null);
    }

    private async Task<Quote> IssueAsync(Guid order, int version, int? previous = null)
    {
        var quote = new Quote(order, version, Guid.NewGuid(), DecisionTime.AddHours(-1),
            [new(QuoteItemType.Material, Guid.NewGuid(), "Filtro", 1, 45m, 45m)]);
        Assert.That(await quotes.TryIssueAsync(quote, previous, default), Is.True);
        return quote;
    }

    private async Task<Dictionary<string, AttributeValue>> ReadDecisionEventAsync(Guid order) =>
        (await Client.GetItemAsync(EventsTable, new() { ["event_key"] = new() { S = $"outbox#quote#{order:D}#1#decision" } }, true)).Item;

    private async Task<WebApplication> StartHostAsync(Guid order, Guid customer, TestClock clock, string? failure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Issuer"] = Issuer,
            ["Jwt:Audience"] = Audience,
            ["Jwt:Key"] = Key
        });
        builder.Services.AddCustomerAuthorization();
        builder.Services.AddSingleton(quotes);
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddSingleton<IOrderCustomerAccess>(new CustomerAccess(order, customer, failure));
        var app = builder.Build();
        app.UseGatewayTestListener();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapQuoteDecisions();
        await app.StartAsync();
        return app;
    }

    private static HttpClient CreateActorClient(WebApplication app, Guid customer, string role = "Customer", bool signedIn = true)
    {
        var http = app.GetTestClient();
        if (!signedIn)
            return http;

        var now = DateTime.UtcNow;
        var token = new JwtSecurityToken(Issuer, Audience,
            [new Claim(ClaimTypes.Role, role), new Claim(ClaimTypes.NameIdentifier, customer.ToString("D"))],
            now.AddMinutes(-1), now.AddMinutes(3),
            new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        http.DefaultRequestHeaders.Add("X-Mecanica-User-Id", customer.ToString("D"));
        http.DefaultRequestHeaders.Add("X-Mecanica-User-Role", role);
        return http;
    }

    private static string Route(Guid order, int version, string action) => $"/Orders/{order:D}/quotes/{version}/{action}";

    private static async Task<HttpResponseMessage> SendAsync(HttpClient http, string method, string route, string? body)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), route);
        if (body is not null)
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return await http.SendAsync(request);
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DecisionTime;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CustomerAccess(Guid order, Guid customer, string? failure) : IOrderCustomerAccess
    {
        public Task<OrderCustomerAccess> CheckAsync(Guid orderId, Guid customerId, CancellationToken cancellationToken)
        {
            if (failure == "unavailable")
                throw new HttpRequestException("Serviço indisponível");
            return Task.FromResult(orderId != order || customerId != customer ? OrderCustomerAccess.NotFound
                : failure == "inactive" ? OrderCustomerAccess.Inactive : OrderCustomerAccess.Allowed);
        }
    }
}
