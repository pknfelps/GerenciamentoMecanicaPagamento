using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace GerenciamentoMecanica.GatewayTesting;

// TestServer has no socket. Model the two physical listeners explicitly in host fixtures.
internal sealed class GatewayTestListener : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.UseGatewayTestListener();
        next(app);
    };
}

internal static class GatewayTestExtensions
{
    internal static IApplicationBuilder UseGatewayTestListener(this IApplicationBuilder app) =>
        app.Use((context, next) =>
        {
            context.Connection.LocalPort = context.Request.IsHttps ? 8443 : 8080;
            return next(context);
        });

    internal static void SetGatewayUser(this HttpClient client, string role, Guid id)
    {
        client.DefaultRequestHeaders.Remove("X-Mecanica-User-Id");
        client.DefaultRequestHeaders.Remove("X-Mecanica-User-Role");
        client.DefaultRequestHeaders.Add("X-Mecanica-User-Id", id.ToString("D"));
        client.DefaultRequestHeaders.Add("X-Mecanica-User-Role", role);
    }
}
