using GerenciamentoMecanica.Authentication;
using System.Security.Claims;

namespace GerenciamentoMecanicaPagamento.Infrastructure.Authentication;

internal static class CustomerAuthorization
{
    internal const string CustomerPolicy = "Customer";
    internal const string PaymentDetailsPolicy = "PaymentDetailsAccess";

    internal static void AddCustomerAuthorization(this IServiceCollection services)
    {
        services.AddGatewayUserIdentity();

        services.AddAuthorizationBuilder()
            .AddPolicy(CustomerPolicy, policy => policy
                .AddAuthenticationSchemes(GatewayUserIdentity.SchemeName)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => TryGetCustomerId(context.User, out _)))
            .AddPolicy(PaymentDetailsPolicy, policy => policy
                .AddAuthenticationSchemes(GatewayUserIdentity.SchemeName, WorkloadAuthenticationHandler.SchemeName)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => TryGetCustomerId(context.User, out _) || WorkloadAuthorization.IsCompositor(context.User)));
    }

    internal static bool TryGetCustomerId(ClaimsPrincipal user, out Guid id)
    {
        id = Guid.Empty;
        var identifiers = user.FindAll(ClaimTypes.NameIdentifier).ToArray();
        return user.IsInRole("Customer") && identifiers is [var claim] &&
            Guid.TryParse(claim.Value, out id) && id != Guid.Empty;
    }
}
