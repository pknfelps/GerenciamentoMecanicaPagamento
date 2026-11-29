using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;

namespace GerenciamentoMecanicaPagamento.Infrastructure.Authentication;

internal static class WorkloadAuthorization
{
    internal const string Audience = "mecanica:pagamento";
    private const string WorkloadScheme = WorkloadAuthenticationHandler.SchemeName;
    internal const string PaymentDetailsRead = "PaymentDetailsRead";
    private const string Compositor = "system:serviceaccount:compositor:compositor";

    internal static void AddWorkloadAuthorization(this IServiceCollection services)
    {
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, WorkloadAuthenticationHandler>(WorkloadScheme, _ => { });
        services.AddSingleton<TokenReviewer>();
        services.AddHttpClient(TokenReviewer.ClientName, client =>
        {
            client.BaseAddress = new Uri("https://kubernetes.default.svc/");
            client.Timeout = TimeSpan.FromSeconds(2);
            client.MaxResponseContentBufferSize = 64 * 1024;
        }).RedactLoggedHeaders(_ => true)
            .ConfigurePrimaryHttpMessageHandler(provider => TokenReviewer.CreateHandler(provider.GetRequiredService<IConfiguration>()));

        services.AddAuthorization(options =>
        {
            AddWorkloadPolicy(options, PaymentDetailsRead, Compositor);
        });
    }

    private static void AddWorkloadPolicy(AuthorizationOptions options, string name, params string[] callers) =>
        options.AddPolicy(name, policy => policy
            .AddAuthenticationSchemes(WorkloadScheme)
            .RequireAuthenticatedUser()
            .RequireAssertion(context => context.User.Identities.Any(identity =>
                identity.AuthenticationType == WorkloadScheme && identity.Name is { } account &&
                callers.Contains(account, StringComparer.Ordinal))));
}
