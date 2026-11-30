using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using GerenciamentoMecanicaPagamento.Endpoints;
using GerenciamentoMecanicaPagamento.Infrastructure.Authentication;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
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

public sealed class PaymentDetailsEndpointTests : DynamoDbLocalTests
{
    private const string Issuer = "payment-details-test-issuer";
    private const string Audience = "payment-details-test-audience";
    private const string Key = "local-signing-key-for-payment-details-tests";
    private static readonly Guid Customer = Guid.Parse("d4bdf92a-a365-40b2-aeb8-c4e7fe7a6a17");
    private readonly FixedClock clock = new();
    private IQuoteStore quotes = null!;
    private IPaymentLedger ledger = null!;
    private string reviewerPath = null!;

    [OneTimeSetUp]
    public async Task SetupRoutes()
    {
        quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
        ledger = new DynamoDbPaymentLedger(Client, quotes, clock,
            new(ChargesTable, OrderChargeStateTable, PaymentsTable, EventsTable, ChargesByOrder));
        reviewerPath = Path.GetTempFileName();
        await File.WriteAllTextAsync(reviewerPath, "test-reviewer-token");
    }

    [OneTimeTearDown]
    public void RemoveReviewerCredential()
    {
        if (reviewerPath is not null)
            File.Delete(reviewerPath);
    }

    [TestCase("active", HttpStatusCode.OK)]
    [TestCase("inactive", HttpStatusCode.Forbidden)]
    [TestCase("missing-order", HttpStatusCode.NotFound)]
    [TestCase("foreign-order", HttpStatusCode.NotFound)]
    [TestCase("unavailable", HttpStatusCode.ServiceUnavailable)]
    [TestCase("mechanic", HttpStatusCode.Forbidden)]
    [TestCase("anonymous", HttpStatusCode.Unauthorized)]
    public async Task CustomerSeesNullableBlocksOnlyForAnAuthorizedOrder(string scenario, HttpStatusCode expected)
    {
        var order = Guid.NewGuid();
        await using var app = await StartAsync(order, scenario);
        using var client = app.GetTestClient();
        if (scenario != "anonymous")
            AuthenticateCustomer(client, scenario == "foreign-order" ? Guid.NewGuid() : Customer,
                scenario == "mechanic" ? "Mechanic" : "Customer");
        using var response = await client.GetAsync(PathFor(scenario == "missing-order" ? Guid.NewGuid() : order));

        Assert.That(response.StatusCode, Is.EqualTo(expected));
        if (expected != HttpStatusCode.OK)
            return;

        Assert.That(response.Headers.CacheControl?.NoStore, Is.True);
        var data = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.That(data.EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "order_id", "quote", "charge", "payment" }));
        Assert.That(data.GetProperty("order_id").GetGuid(), Is.EqualTo(order));
        foreach (var block in new[] { "quote", "charge", "payment" })
            Assert.That(data.GetProperty(block).ValueKind, Is.EqualTo(JsonValueKind.Null));
    }

    [Test]
    public async Task ReturnsRevisedAndThenApprovedQuotesUsingStoredPricesAndDecision()
    {
        var order = Guid.NewGuid();
        await using var app = await StartAsync(order);
        using var client = app.GetTestClient();
        AuthenticateCustomer(client, Customer);
        var first = await IssueAsync(order, 1);
        Assert.That(await quotes.TryDecideAsync(first.Decide(Customer, QuoteDecisionType.RequestChanges, "Rever proposta",
            clock.GetUtcNow()), default), Is.True);

        var revision = (await client.GetFromJsonAsync<JsonElement>(PathFor(order))).GetProperty("quote");
        var decision = revision.GetProperty("decision");
        Assert.That(revision.GetProperty("status").GetString(), Is.EqualTo("CHANGES_REQUESTED"));
        Assert.That(decision.GetProperty("recorded_at").GetDateTimeOffset(), Is.EqualTo(clock.GetUtcNow()));
        Assert.That(decision.GetProperty("comment").GetString(), Is.EqualTo("Rever proposta"));

        var second = await IssueAsync(order, 2, previous: 1);
        var beforeApproval = (await client.GetFromJsonAsync<JsonElement>(PathFor(order))).GetProperty("quote");
        Assert.That(beforeApproval.GetProperty("version").GetInt32(), Is.EqualTo(2));
        Assert.That(beforeApproval.GetProperty("status").GetString(), Is.EqualTo("AWAITING_DECISION"));

        await ApproveAsync(second);
        var approved = (await client.GetFromJsonAsync<JsonElement>(PathFor(order))).GetProperty("quote");
        Assert.That(approved.GetProperty("version").GetInt32(), Is.EqualTo(2));
        Assert.That(approved.GetProperty("status").GetString(), Is.EqualTo("APPROVED"));
        Assert.That(approved.GetProperty("total").GetDecimal(), Is.EqualTo(25.50m));
        Assert.That(approved.GetProperty("currency").GetString(), Is.EqualTo("BRL"));
        var item = approved.GetProperty("items")[0];
        Assert.That(item.GetProperty("type").GetString(), Is.EqualTo("SERVICE"));
        Assert.That(item.GetProperty("unit_price").GetDecimal(), Is.EqualTo(12.75m));
        Assert.That(item.GetProperty("subtotal").GetDecimal(), Is.EqualTo(25.50m));
        Assert.That(item.GetProperty("description").GetString(), Is.EqualTo("Reparo"));
    }

    [Test]
    public async Task ReturnsCurrentChargeAndOnlyItsConfirmedPaymentAndHidesQrFromTheCompositor()
    {
        var order = Guid.NewGuid();
        var serviceToken = WorkloadAuthorizationTests.CreateToken("compositor");
        await using var app = await StartAsync(order, serviceToken: serviceToken);
        using var client = app.GetTestClient();
        using var compositor = app.GetTestClient();
        AuthenticateCustomer(client, Customer);
        compositor.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", serviceToken);
        var initial = await StartChargeAsync(order);
        var creating = await client.GetFromJsonAsync<JsonElement>(PathFor(order));
        Assert.That(creating.GetProperty("charge").GetProperty("status").GetString(), Is.EqualTo("CREATING"));
        Assert.That(creating.TryGetProperty("payment_instructions", out _), Is.False);

        var now = clock.GetUtcNow();
        await MakePayableAsync(initial, "old-resource", "old-qr", now);
        var overdue = await client.GetFromJsonAsync<JsonElement>(PathFor(order));
        Assert.That(overdue.GetProperty("charge").GetProperty("status").GetString(), Is.EqualTo("PENDING"));
        Assert.That(overdue.TryGetProperty("payment_instructions", out _), Is.False);

        Assert.That((await ledger.RecordChargeOutcomeAsync(initial.ChargeId, new(ChargeStatus.Expired, "old-resource")))!.Status,
            Is.EqualTo(ChargeStatus.Expired));
        var current = (await ledger.ReplaceChargeAsync(new(order, initial.ChargeId, Guid.NewGuid(), true)))!;
        await MakePayableAsync(current, "current-resource", "current-qr", now.AddMinutes(10));
        var pending = await client.GetFromJsonAsync<JsonElement>(PathFor(order));
        Assert.That(pending.GetProperty("charge").GetProperty("charge_id").GetGuid(), Is.EqualTo(current.ChargeId));
        Assert.That(pending.GetProperty("charge").GetProperty("quote_version").GetInt32(), Is.EqualTo(current.QuoteVersion));
        Assert.That(pending.GetProperty("charge").GetProperty("amount").GetDecimal(), Is.EqualTo(current.Amount));
        Assert.That(pending.GetProperty("payment_instructions").GetProperty("qr_data").GetString(), Is.EqualTo("current-qr"));

        var internalView = await compositor.GetFromJsonAsync<JsonElement>(PathFor(order));
        Assert.That(internalView.GetProperty("charge").GetProperty("charge_id").GetGuid(), Is.EqualTo(current.ChargeId));
        Assert.That(internalView.GetProperty("quote").GetProperty("status").GetString(), Is.EqualTo("APPROVED"));
        Assert.That(internalView.TryGetProperty("payment_instructions", out _), Is.False);
        Assert.That(internalView.GetRawText(), Does.Not.Contain("current-resource").And.Not.Contain("current-qr"));

        var credited = new ProviderTransaction("confirmed", "processed", current.Amount, current.Currency, "accredited", "pix", now);
        var verified = new ProviderOrder("current-resource", current.ChargeId.ToString("D"), "processed",
            current.Amount, current.Amount, current.Currency, [credited]);
        Assert.That((await ledger.RecordCreditAsync(current.ChargeId, verified, credited.PaymentId, true))!.Status,
            Is.EqualTo(PaymentStatus.Approved));
        var extra = credited with { PaymentId = "additional", Method = "card" };
        Assert.That((await ledger.RecordCreditAsync(current.ChargeId, verified with { Transactions = [extra] }, extra.PaymentId, true))!.Status,
            Is.EqualTo(PaymentStatus.ReviewRequired));

        var paid = await client.GetFromJsonAsync<JsonElement>(PathFor(order));
        Assert.That(paid.GetProperty("charge").GetProperty("status").GetString(), Is.EqualTo("PAID"));
        Assert.That(paid.GetProperty("payment").GetProperty("status").GetString(), Is.EqualTo("APPROVED"));
        Assert.That(paid.GetProperty("payment").GetProperty("confirmed_at").GetDateTimeOffset(), Is.EqualTo(now));
        Assert.That(paid.GetProperty("payment").GetProperty("method").GetString(), Is.EqualTo("pix"));
        Assert.That(paid.TryGetProperty("payment_instructions", out _), Is.False);
    }

    [TestCase("compositor", "valid", false, HttpStatusCode.NotFound)]
    [TestCase("os", "valid", true, HttpStatusCode.Forbidden)]
    [TestCase("compositor", "unavailable", true, HttpStatusCode.ServiceUnavailable)]
    public async Task ServiceAccountRequiresTheVerifiedCompositorAndAnExistingOrder(string caller,
        string scenario, bool knownOrder, HttpStatusCode expected)
    {
        var order = Guid.NewGuid();
        var serviceToken = WorkloadAuthorizationTests.CreateToken(caller);
        await using var app = await StartAsync(order, serviceToken: serviceToken, caller: caller, reviewScenario: scenario);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", serviceToken);
        using var response = await client.GetAsync(PathFor(knownOrder ? order : Guid.NewGuid()));

        Assert.That(response.StatusCode, Is.EqualTo(expected));
    }

    [Test]
    public async Task InvalidCurrentChargePointerReturnsUnavailableInsteadOfPartialFinancialData()
    {
        var order = Guid.NewGuid();
        await Client.PutItemAsync(OrderChargeStateTable, new()
        {
            ["order_id"] = new() { S = order.ToString("D") },
            ["initial_charge_id"] = new() { S = Guid.NewGuid().ToString("D") },
            ["current_charge_id"] = new() { S = Guid.NewGuid().ToString("D") }
        });
        await using var app = await StartAsync(order);
        using var client = app.GetTestClient();
        AuthenticateCustomer(client, Customer);
        using var response = await client.GetAsync(PathFor(order));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That(await response.Content.ReadAsStringAsync(), Does.Not.Contain("current_charge_id"));
    }

    private async Task<WebApplication> StartAsync(Guid order, string scenario = "active", string? serviceToken = null,
        string caller = "compositor", string reviewScenario = "valid")
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["Jwt:Issuer"] = Issuer;
        builder.Configuration["Jwt:Audience"] = Audience;
        builder.Configuration["Jwt:Key"] = Key;
        builder.Configuration["WorkloadIdentity:ReviewerTokenFile"] = reviewerPath;
        builder.Services.AddCustomerAuthorization(builder.Configuration);
        builder.Services.AddWorkloadAuthorization();
        builder.Services.AddHttpClient(TokenReviewer.ClientName).ConfigurePrimaryHttpMessageHandler(() =>
            new WorkloadAuthorizationTests.ReviewEndpoint(serviceToken, caller, reviewScenario));
        var access = new OrderAccess(order, scenario);
        builder.Services.AddSingleton<IOrderCustomerAccess>(access);
        builder.Services.AddSingleton<IOrderPaymentState>(access);
        builder.Services.AddSingleton(quotes);
        builder.Services.AddSingleton(ledger);
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddScoped<PaymentDetailsReader>();
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapPaymentDetails();
        await app.StartAsync();
        return app;
    }

    private async Task<Charge> StartChargeAsync(Guid order)
    {
        var quote = await IssueAsync(order, 1);
        await ApproveAsync(quote);
        return (await ledger.StartChargeAsync(new(quote.OrderId, quote.Version, quote.LockOperationId)))!;
    }

    private async Task<Quote> IssueAsync(Guid order, int version, int? previous = null)
    {
        var quote = new Quote(order, version, Guid.NewGuid(), clock.GetUtcNow(),
            [new(QuoteItemType.Service, Guid.NewGuid(), "Reparo", 2, 12.75m, 25.50m)]);
        Assert.That(await quotes.TryIssueAsync(quote, previous, default), Is.True);
        return quote;
    }

    private async Task ApproveAsync(Quote quote) =>
        Assert.That(await quotes.TryDecideAsync(quote.Decide(Customer, QuoteDecisionType.Approve, null, clock.GetUtcNow()),
            default), Is.True);

    private async Task MakePayableAsync(Charge charge, string resource, string qr, DateTimeOffset expiresAt) =>
        Assert.That((await ledger.RecordChargeOutcomeAsync(charge.ChargeId, new(ChargeStatus.Pending, resource, qr, expiresAt)))!.Status,
            Is.EqualTo(ChargeStatus.Pending));

    private static void AuthenticateCustomer(HttpClient client, Guid id, string role = "Customer")
    {
        var now = DateTime.UtcNow;
        var token = new JwtSecurityToken(Issuer, Audience,
            [new Claim(ClaimTypes.Role, role), new Claim(ClaimTypes.NameIdentifier, id.ToString("D"))],
            now.AddMinutes(-1), now.AddMinutes(3),
            new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        client.DefaultRequestHeaders.Add("X-Mecanica-User-Id", id.ToString("D"));
        client.DefaultRequestHeaders.Add("X-Mecanica-User-Role", role);
    }

    private static string PathFor(Guid order) => $"/Orders/{order:D}/payment-details";

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 30, 15, 0, 0, TimeSpan.Zero);
    }

    private sealed class OrderAccess(Guid order, string scenario) : IOrderCustomerAccess, IOrderPaymentState
    {
        public Task<OrderCustomerAccess> CheckAsync(Guid id, Guid customer, CancellationToken cancellationToken)
        {
            if (scenario == "unavailable")
                throw new HttpRequestException("Dependência indisponível.");
            if (id != order || customer != Customer)
                return Task.FromResult(OrderCustomerAccess.NotFound);
            return Task.FromResult(scenario == "inactive" ? OrderCustomerAccess.Inactive : OrderCustomerAccess.Allowed);
        }

        public Task<OrderPaymentState?> ReadPaymentStateAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult<OrderPaymentState?>(id == order ? new("WaitingForPayment", 1) : null);
    }
}
