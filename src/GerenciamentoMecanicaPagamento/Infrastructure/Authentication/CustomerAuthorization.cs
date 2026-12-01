using GerenciamentoMecanica.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Security.Claims;
using System.Text;

namespace GerenciamentoMecanicaPagamento.Infrastructure.Authentication;

internal static class CustomerAuthorization
{
    internal const string CustomerPolicy = "Customer";
    internal const string PaymentDetailsPolicy = "PaymentDetailsAccess";

    internal static void AddCustomerAuthorization(this IServiceCollection services, IConfiguration configuration)
    {
        var issuer = configuration["Jwt:Issuer"];
        var audience = configuration["Jwt:Audience"];
        var key = configuration["Jwt:Key"];
        var configured = !string.IsNullOrWhiteSpace(issuer) && !string.IsNullOrWhiteSpace(audience) && key is { Length: >= 32 };

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            if (!configured)
            {
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        context.NoResult();
                        return Task.CompletedTask;
                    }
                };
                return;
            }

            options.Events = new JwtBearerEvents { OnTokenValidated = GatewayUserIdentity.ApplyAsync };
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                ValidIssuer = issuer,
                ValidAudience = audience,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key!)),
                ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                ClockSkew = TimeSpan.Zero
            };
        });

        services.AddAuthorizationBuilder()
            .AddPolicy(CustomerPolicy, policy => policy
                .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => TryGetCustomerId(context.User, out _)))
            .AddPolicy(PaymentDetailsPolicy, policy => policy
                .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme, WorkloadAuthenticationHandler.SchemeName)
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
