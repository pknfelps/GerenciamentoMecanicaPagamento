using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using GerenciamentoMecanicaPagamento.Infrastructure.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GerenciamentoMecanicaPagamento.Endpoints;

internal static class QuoteDecisionEndpoints
{
    internal static void MapQuoteDecisions(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/Orders/{order_id}/quotes/{quote_version}")
            .RequireAuthorization(CustomerAuthorization.CustomerPolicy);

        group.MapPatch("/decision", (
            [FromRoute(Name = "order_id")] Guid orderId, [FromRoute(Name = "quote_version")] int version,
            DecisionBody body, ClaimsPrincipal user, IQuoteStore quotes, IOrderCustomerAccess access, TimeProvider clock,
            CancellationToken cancellationToken) =>
            DecideAsync(orderId, version, body.Approved ? QuoteDecisionType.Approve : QuoteDecisionType.Reject, null,
                user, quotes, access, clock, cancellationToken));

        group.MapPost("/request-changes", (
            [FromRoute(Name = "order_id")] Guid orderId, [FromRoute(Name = "quote_version")] int version,
            [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RequestChangesBody? body, ClaimsPrincipal user,
            IQuoteStore quotes, IOrderCustomerAccess access, TimeProvider clock, CancellationToken cancellationToken) =>
            DecideAsync(orderId, version, QuoteDecisionType.RequestChanges, body?.Comment,
                user, quotes, access, clock, cancellationToken));
    }

    private static async Task<IResult> DecideAsync(Guid orderId, int version, QuoteDecisionType type, string? comment,
        ClaimsPrincipal user, IQuoteStore quotes, IOrderCustomerAccess access, TimeProvider clock, CancellationToken cancellationToken)
    {
        var customerId = Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
        try
        {
            var quote = await QuoteService.DecideCoreAsync(quotes, access, clock,
                new(orderId, version, customerId, type, comment), cancellationToken);

            return TypedResults.Ok(new DecisionResponse(quote.OrderId, quote.Version,
                JsonNamingPolicy.SnakeCaseUpper.ConvertName(quote.Status.ToString()), quote.Decision!.RecordedAt.UtcDateTime));
        }
        catch (QuoteFailure failure) when (failure.Kind is QuoteFailureKind.InvalidRequest or QuoteFailureKind.Forbidden
            or QuoteFailureKind.NotFound or QuoteFailureKind.Conflict)
        {
            var (status, title) = failure.Kind switch
            {
                QuoteFailureKind.InvalidRequest => (400, "Requisição inválida"),
                QuoteFailureKind.Forbidden => (403, "Acesso negado"),
                QuoteFailureKind.NotFound => (404, "Recurso não encontrado"),
                _ => (409, "Conflito na decisão do orçamento")
            };
            return TypedResults.Problem(statusCode: status, title: title, detail: failure.Message);
        }
        catch (HttpRequestException)
        {
            return TypedResults.Problem(statusCode: 503, title: "Validação de titularidade indisponível");
        }
    }

    private sealed record DecisionBody([property: JsonRequired] bool Approved);
    private sealed record RequestChangesBody(string? Comment);

    private sealed record DecisionResponse(
        [property: JsonPropertyName("order_id")] Guid OrderId,
        [property: JsonPropertyName("quote_version")] int QuoteVersion,
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("decided_at")] DateTime DecidedAt);
}
