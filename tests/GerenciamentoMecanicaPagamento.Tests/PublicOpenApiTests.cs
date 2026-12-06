using GerenciamentoMecanica.OpenApi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed class PublicOpenApiTests
{
    [Test]
    public async Task OpenApiIncludesAuthenticationAndOmitsInternalRoutes()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication().AddBearerToken();
        builder.Services.AddAuthorization();
        builder.Services.AddPublicOpenApi();

        await using var app = builder.Build();
        app.MapOpenApi();
        app.MapGet("/protected", () => "ok").RequireAuthorization();
        app.MapPost("/webhook", () => "ok").RequireAuthorization().AllowAnonymous();
        app.MapGet("/internal/read", () => "ok");
        app.MapGet("/health/live", () => "ok");
        await app.StartAsync();

        using var client = app.GetTestClient();
        using var document = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
        var paths = document.RootElement.GetProperty("paths");
        Assert.Multiple(() =>
        {
            Assert.That(paths.GetProperty("/protected").GetProperty("get").GetProperty("security")[0]
                .TryGetProperty("Bearer", out _), Is.True);
            Assert.That(paths.GetProperty("/webhook").GetProperty("post").TryGetProperty("security", out _), Is.False);
            Assert.That(paths.TryGetProperty("/internal/read", out _), Is.False);
            Assert.That(paths.TryGetProperty("/health/live", out _), Is.False);
        });
    }
}
