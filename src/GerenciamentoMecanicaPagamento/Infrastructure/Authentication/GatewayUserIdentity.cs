using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using System.Security.Claims;
using System.Text.Encodings.Web;

namespace GerenciamentoMecanica.Authentication;

internal static class GatewayUserIdentity
{
    internal const string SchemeName = "GatewayUser";
    internal const string UserIdHeader = "X-Mecanica-User-Id";
    internal const string RoleHeader = "X-Mecanica-User-Role";
    internal const int ListenerPort = 8080;

    internal static void AddGatewayUserIdentity(this IServiceCollection services) =>
        services.AddAuthentication(SchemeName)
            .AddScheme<AuthenticationSchemeOptions, GatewayUserAuthenticationHandler>(SchemeName, _ => { });
}

// HTTP/8080 is reachable only through the private Gateway NLB, enforced by ingress policy.
// HTTPS/8443 belongs to ServiceAccount/TokenReview and never accepts user-context headers.
internal sealed class GatewayUserAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var hasId = Request.Headers.TryGetValue(GatewayUserIdentity.UserIdHeader, out var ids);
        var hasRole = Request.Headers.TryGetValue(GatewayUserIdentity.RoleHeader, out var roles);
        if (!hasId && !hasRole)
            return Task.FromResult(AuthenticateResult.NoResult());

        if (Request.IsHttps || Context.Connection.LocalPort != GatewayUserIdentity.ListenerPort ||
            ids.Count != 1 || roles.Count != 1 ||
            !Guid.TryParseExact(ids[0], "D", out var id) || id == Guid.Empty ||
            roles[0] is not ("Admin" or "Mechanic" or "Customer"))
            return Task.FromResult(AuthenticateResult.Fail("Invalid Gateway user context or listener."));

        var identity = new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, id.ToString("D")),
            new Claim(ClaimTypes.Role, roles[0]!)
        ], GatewayUserIdentity.SchemeName);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}
