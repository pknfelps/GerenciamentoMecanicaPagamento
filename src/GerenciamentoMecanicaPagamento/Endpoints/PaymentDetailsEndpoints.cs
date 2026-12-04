using Amazon.Runtime;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using GerenciamentoMecanicaPagamento.Infrastructure.Authentication;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GerenciamentoMecanicaPagamento.Endpoints;

internal static class PaymentDetailsEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    internal static void MapPaymentDetails(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapGet("/Orders/{order_id}/payment-details", GetAsync)
            .RequireAuthorization(CustomerAuthorization.PaymentDetailsPolicy);

    private static async Task<IResult> GetAsync([FromRoute(Name = "order_id")] Guid orderId, ClaimsPrincipal user,
        HttpContext http, IOrderCustomerAccess customerAccess, IOrderPaymentState orders, PaymentDetailsReader reader,
        TimeProvider clock, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (orderId == Guid.Empty)
            return TypedResults.Problem(statusCode: 400, title: "Informe o UUID da OS");

        var isCustomer = false;
        try
        {
            if (WorkloadAuthorization.IsCompositor(user))
            {
                if (await orders.ReadPaymentStateAsync(orderId, cancellationToken) is null)
                    return NotFound();
            }
            else if (CustomerAuthorization.TryGetCustomerId(user, out var customerId))
            {
                switch (await customerAccess.CheckAsync(orderId, customerId, cancellationToken))
                {
                    case OrderCustomerAccess.NotFound:
                        return NotFound();
                    case OrderCustomerAccess.Inactive:
                        return TypedResults.Problem(statusCode: 403, title: "O cadastro do cliente está inativo");
                    case OrderCustomerAccess.Allowed:
                        isCustomer = true;
                        break;
                    default:
                        throw new InvalidOperationException("Resultado desconhecido da verificação de titularidade.");
                }
            }
            else
                return TypedResults.Forbid();

            var snapshot = await reader.GetAsync(orderId, cancellationToken);
            return TypedResults.Json(ToResponse(orderId, snapshot, isCustomer, clock.GetUtcNow()), Json);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
            error is HttpRequestException or AmazonServiceException or AmazonClientException or InvalidOperationException or
                KeyNotFoundException or FormatException or OperationCanceledException)
        {
            loggers.CreateLogger(nameof(PaymentDetailsEndpoints)).LogWarning(
                "Falha na consulta financeira. ExceptionType: {ExceptionType}", error.GetType().Name);
            return TypedResults.Problem(statusCode: 503, title: "Consulta financeira indisponível");
        }
    }

    private static IResult NotFound() => TypedResults.Problem(statusCode: 404, title: "Ordem não encontrada");

    private static PaymentDetailsResponse ToResponse(Guid orderId, PaymentDetailsSnapshot snapshot, bool isCustomer, DateTimeOffset now)
    {
        var quote = snapshot.Quote is { } q ? new QuoteResponse(q.Version, Status(q.Status), q.IssuedAt, q.Currency,
            q.Items.Select(item => new QuoteItemResponse(Status(item.Type), item.Description, item.Quantity, item.UnitPrice,
                item.Subtotal)).ToArray(), q.Total, q.Decision is { } decision ? new(decision.RecordedAt, decision.Comment) : null) : null;
        var current = snapshot.Charge;
        var displayStatus = current is { Status: ChargeStatus.Pending, ExpiresAt: DateTimeOffset expiresAt } && expiresAt <= now
            ? ChargeStatus.Expired
            : current?.Status;
        var charge = current is not null && displayStatus is ChargeStatus status
            ? new ChargeResponse(current.ChargeId, current.QuoteVersion, Status(status),
                current.Amount, current.Currency, current.ExpiresAt)
            : null;
        var payment = snapshot.Payment is { } p ? new PaymentResponse(Status(p.Status), p.ApprovedAt!.Value, p.Method) : null;
        var instructions = isCustomer && displayStatus == ChargeStatus.Pending &&
            current?.QrData is { } qrData && !string.IsNullOrWhiteSpace(qrData)
            ? new PaymentInstructions(qrData)
            : null;
        return new(orderId, quote, charge, payment, instructions);
    }

    private static string Status<T>(T value) where T : struct, Enum =>
        JsonNamingPolicy.SnakeCaseUpper.ConvertName(value.ToString());

    private sealed record PaymentDetailsResponse(Guid OrderId, QuoteResponse? Quote, ChargeResponse? Charge, PaymentResponse? Payment,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PaymentInstructions? PaymentInstructions);
    private sealed record QuoteResponse(int Version, string Status, DateTimeOffset IssuedAt, string Currency,
        IReadOnlyList<QuoteItemResponse> Items, decimal Total, QuoteDecisionResponse? Decision);
    private sealed record QuoteItemResponse(string Type, string Description, int Quantity, decimal UnitPrice, decimal Subtotal);
    private sealed record QuoteDecisionResponse(DateTimeOffset RecordedAt, string? Comment);
    private sealed record ChargeResponse(Guid ChargeId, int QuoteVersion, string Status, decimal Amount, string Currency, DateTimeOffset? ExpiresAt);
    private sealed record PaymentResponse(string Status, DateTimeOffset ConfirmedAt, string? Method);
    private sealed record PaymentInstructions(string QrData);
}
