using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace GerenciamentoMecanicaPagamento.Infrastructure.Authentication;

internal sealed class WorkloadAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    TokenReviewer reviewer) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    internal const string SchemeName = "KubernetesServiceAccount";
    private bool reviewUnavailable;

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Request.Headers.Authorization.Count != 1 ||
            !AuthenticationHeaderValue.TryParse(Request.Headers.Authorization.ToString(), out var authorization) ||
            !authorization.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
            authorization.Parameter is not { } token || !LooksLikeServiceAccount(token))
            return AuthenticateResult.NoResult();

        try
        {
            var username = await reviewer.ReviewAsync(token, Context.RequestAborted);
            if (username is null)
                return AuthenticateResult.Fail("Token de ServiceAccount inválido para este serviço.");

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, username)], SchemeName);
            return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException or
            JsonException or System.Security.Cryptography.CryptographicException ||
            error is OperationCanceledException && !Context.RequestAborted.IsCancellationRequested)
        {
            reviewUnavailable = true;
            Logger.LogWarning("TokenReview indisponível ({ErrorType}).", error.GetType().Name);
            return AuthenticateResult.Fail("Não foi possível verificar a identidade de serviço.");
        }
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (!reviewUnavailable)
        {
            Response.Headers.WWWAuthenticate = "Bearer";
            return base.HandleChallengeAsync(properties);
        }

        Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return Task.CompletedTask;
    }

    // This is only a scheme selector so a user JWT is never forwarded to Kubernetes.
    // Authorization uses the username from TokenReview exclusively.
    private static bool LooksLikeServiceAccount(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3 || parts.Any(string.IsNullOrEmpty))
            return false;

        try
        {
            using var payload = JsonDocument.Parse(WebEncoders.Base64UrlDecode(parts[1]));
            return payload.RootElement.ValueKind == JsonValueKind.Object &&
                payload.RootElement.TryGetProperty("sub", out var subject) &&
                subject.ValueKind == JsonValueKind.String &&
                subject.GetString()!.StartsWith("system:serviceaccount:", StringComparison.Ordinal);
        }
        catch (Exception error) when (error is FormatException or JsonException)
        {
            return false;
        }
    }
}
