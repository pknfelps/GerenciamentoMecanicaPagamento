using GerenciamentoMecanica.GatewayTesting;
using GerenciamentoMecanicaPagamento.Infrastructure.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed class CustomerAuthorizationTests
{
    private const string Issuer = "payment-tests-issuer";
    private const string Audience = "payment-tests-audience";
    private const string Key = "local-test-signing-key-for-payment-user-context";
    private static readonly Guid CustomerId = Guid.Parse("5abc95b3-18db-4393-b9ed-d5b632007aa9");

    [TestCase("Customer", "Customer", HttpStatusCode.OK)]
    [TestCase("Mechanic", "Mechanic", HttpStatusCode.Forbidden)]
    [TestCase("Mechanic", "Customer", HttpStatusCode.OK)]
    [TestCase(null, "Customer", HttpStatusCode.OK)]
    public async Task CustomerRouteUsesTheVerifiedUserContext(string? jwtRole, string headerRole, HttpStatusCode expected)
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
        builder.Services.AddWorkloadAuthorization();
        await using var app = builder.Build();
        app.UseGatewayTestListener();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/customer", (ClaimsPrincipal user) => user.FindFirst(ClaimTypes.NameIdentifier)!.Value)
            .RequireAuthorization(CustomerAuthorization.CustomerPolicy);
        app.MapGet("/internal/read", () => "read")
            .RequireAuthorization(WorkloadAuthorization.PaymentDetailsRead);
        await app.StartAsync();

        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Mecanica-User-Id", CustomerId.ToString("D"));
        client.DefaultRequestHeaders.Add("X-Mecanica-User-Role", headerRole);
        if (jwtRole is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(jwtRole));

        using var response = await client.GetAsync("/customer");
        Assert.That(response.StatusCode, Is.EqualTo(expected));
        if (expected == HttpStatusCode.OK)
            Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo(CustomerId.ToString("D")));
        using var workloadResponse = await client.GetAsync("/internal/read");
        Assert.That(workloadResponse.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    private static string CreateToken(string role)
    {
        var now = DateTime.UtcNow;
        var claims = new[] { new Claim(ClaimTypes.Role, role), new Claim(ClaimTypes.NameIdentifier, CustomerId.ToString("D")) };
        var token = new JwtSecurityToken(Issuer, Audience, claims, now.AddMinutes(-1), now.AddMinutes(3),
            new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
