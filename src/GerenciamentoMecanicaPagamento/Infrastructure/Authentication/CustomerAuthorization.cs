using GerenciamentoMecanica.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Text;

namespace GerenciamentoMecanicaPagamento.Infrastructure.Authentication;

internal static class CustomerAuthorization
{
    internal const string CustomerPolicy = "Customer";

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

        services.AddAuthorizationBuilder().AddPolicy(CustomerPolicy, policy => policy
            .AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireRole("Customer")
            .RequireAssertion(context =>
            {
                var ids = context.User.FindAll(System.Security.Claims.ClaimTypes.NameIdentifier).ToArray();
                return ids is [var id] && Guid.TryParse(id.Value, out var customerId) && customerId != Guid.Empty;
            }));
    }
}
