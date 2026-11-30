using Microsoft.AspNetCore.Authentication.JwtBearer;
using System.Security.Claims;

namespace GerenciamentoMecanica.Authentication;

internal static class GatewayUserIdentity
{
    internal const string UserIdHeader = "X-Mecanica-User-Id";
    internal const string RoleHeader = "X-Mecanica-User-Role";

    // Keep the signed JWT as proof until the Gateway listener's ingress is verified in Hom.
    internal static Task ApplyAsync(TokenValidatedContext context)
    {
        var headers = context.Request.Headers;
        var hasUserId = headers.TryGetValue(UserIdHeader, out var userIds);
        var hasRole = headers.TryGetValue(RoleHeader, out var roles);
        if (!hasUserId && !hasRole)
            return Task.CompletedTask;

        var signedIdentity = context.Principal?.Identity as ClaimsIdentity;
        var signedIds = signedIdentity?.FindAll(ClaimTypes.NameIdentifier).ToArray();
        var signedRoles = signedIdentity?.FindAll(signedIdentity.RoleClaimType).ToArray();
        var role = roles.Count == 1 ? roles[0] : null;
        if (userIds.Count != 1 || !Guid.TryParseExact(userIds[0], "D", out var userId) || userId == Guid.Empty ||
            role is not ("Admin" or "Mechanic" or "Customer") ||
            signedIds is not [var signedId] || !Guid.TryParse(signedId.Value, out var expectedId) || expectedId != userId ||
            signedRoles is not [var signedRole] || signedRole.Value != role)
        {
            context.Fail("Invalid Gateway user context.");
            return Task.CompletedTask;
        }

        var identity = new ClaimsIdentity(signedIdentity!);
        identity.RemoveClaim(identity.FindFirst(ClaimTypes.NameIdentifier)!);
        identity.RemoveClaim(identity.FindFirst(identity.RoleClaimType)!);
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, userId.ToString("D")));
        identity.AddClaim(new Claim(identity.RoleClaimType, role));
        context.Principal = new ClaimsPrincipal(identity);
        return Task.CompletedTask;
    }
}
