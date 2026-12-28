using GerenciamentoMecanica.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;

namespace GerenciamentoMecanica.GatewayTesting;

public sealed class GatewayUserIdentityTests
{
    private const string Id = "d6221a66-8114-4d0b-b088-397b8d0d5393";

    [TestCase("valid", 8080, false, HttpStatusCode.OK)]
    [TestCase("valid", 8443, true, HttpStatusCode.Unauthorized)]
    [TestCase("valid", 8443, false, HttpStatusCode.Unauthorized)]
    [TestCase("valid", 8080, true, HttpStatusCode.Unauthorized)]
    [TestCase("valid", 0, false, HttpStatusCode.Unauthorized)]
    [TestCase("absent", 8080, false, HttpStatusCode.Unauthorized)]
    [TestCase("missing-id", 8080, false, HttpStatusCode.Unauthorized)]
    [TestCase("missing-role", 8080, false, HttpStatusCode.Unauthorized)]
    [TestCase("duplicate-id", 8080, false, HttpStatusCode.Unauthorized)]
    [TestCase("duplicate-role", 8080, false, HttpStatusCode.Unauthorized)]
    [TestCase("comma-role", 8080, false, HttpStatusCode.Unauthorized)]
    [TestCase("comma-id", 8080, false, HttpStatusCode.Unauthorized)]
    [TestCase("empty-id", 8080, false, HttpStatusCode.Unauthorized)]
    [TestCase("compact-id", 8080, false, HttpStatusCode.Unauthorized)]
    [TestCase("invalid-id", 8080, false, HttpStatusCode.Unauthorized)]
    [TestCase("unknown-role", 8080, false, HttpStatusCode.Unauthorized)]
    [TestCase("lowercase-role", 8080, false, HttpStatusCode.Unauthorized)]
    [TestCase("blank-role", 8080, false, HttpStatusCode.Unauthorized)]
    [TestCase("legacy-header", 8080, false, HttpStatusCode.Unauthorized)]
    [TestCase("bearer-only", 8080, false, HttpStatusCode.Unauthorized)]
    public async Task AcceptsOnlyCompleteContextOnTheProtectedGatewayListener(
        string scenario, int port, bool https, HttpStatusCode expected)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddGatewayUserIdentity();
        builder.Services.AddAuthorization();
        await using var app = builder.Build();
        app.Use((context, next) =>
        {
            context.Connection.LocalPort = port;
            context.Request.Scheme = https ? "https" : "http";
            return next(context);
        });
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/identity", (ClaimsPrincipal user) => new
        {
            id = user.FindFirst(ClaimTypes.NameIdentifier)!.Value,
            role = user.FindFirst(ClaimTypes.Role)!.Value,
            scheme = user.Identity!.AuthenticationType
        }).RequireAuthorization();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/identity");
        if (scenario is not ("absent" or "bearer-only" or "legacy-header"))
        {
            if (scenario != "missing-id")
                request.Headers.Add("X-Mecanica-User-Id", scenario switch
                {
                    "empty-id" => Guid.Empty.ToString("D"),
                    "compact-id" => Guid.Parse(Id).ToString("N"),
                    "invalid-id" => "invalid",
                    "comma-id" => Id + "," + Id,
                    _ => Id
                });
            if (scenario != "missing-role")
                request.Headers.TryAddWithoutValidation("X-Mecanica-User-Role", scenario switch
                {
                    "unknown-role" => "Service",
                    "lowercase-role" => "mechanic",
                    "blank-role" => " ",
                    "comma-role" => "Mechanic,Admin",
                    _ => "Mechanic"
                });
            if (scenario == "duplicate-id") request.Headers.Add("x-mecanica-user-id", Id);
            if (scenario == "duplicate-role") request.Headers.Add("x-mecanica-user-role", "Mechanic");
        }
        if (scenario == "legacy-header") request.Headers.Add("X-Role", "Mechanic");
        // A Bearer can be present, but it is not a user identity source in these services.
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "opaque-user-token");
        using var response = await client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(expected));
        if (expected == HttpStatusCode.OK)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.That(body, Does.Contain(Id).And.Contain("Mechanic").And.Contain("GatewayUser"));
        }
    }

    [TestCase("Admin", HttpStatusCode.Forbidden)]
    [TestCase("Mechanic", HttpStatusCode.Forbidden)]
    [TestCase("Customer", HttpStatusCode.OK)]
    public async Task RouteRoleAuthorizationStillAppliesWithoutAJwtKey(string role, HttpStatusCode expected)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddGatewayUserIdentity();
        builder.Services.AddAuthorizationBuilder().AddPolicy("customer", policy => policy.RequireAuthenticatedUser().RequireRole("Customer"));
        await using var app = builder.Build();
        app.UseGatewayTestListener();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/customer", () => "customer").RequireAuthorization("customer");
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.SetGatewayUser(role, Guid.Parse(Id));
        using var response = await client.GetAsync("/customer");
        Assert.That(response.StatusCode, Is.EqualTo(expected));
    }
}
