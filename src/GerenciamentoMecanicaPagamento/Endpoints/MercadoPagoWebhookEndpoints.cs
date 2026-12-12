using Amazon.Runtime;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Infrastructure;
using GerenciamentoMecanicaPagamento.Infrastructure.Authentication;
using Microsoft.AspNetCore.Http.Features;
using System.Text.Json;

namespace GerenciamentoMecanicaPagamento.Endpoints;

internal static class MercadoPagoWebhookEndpoints
{
    private const int MaxBodyBytes = 64 * 1024;
    private const string Provider = "mercado-pago";
    private const string ResourceType = "order";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        AllowDuplicateProperties = false,
        MaxDepth = 16
    };

    internal static void MapMercadoPagoWebhook(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost("/webhooks/mercado-pago", ReceiveAsync).AllowAnonymous();

    private static async Task<IResult> ReceiveAsync(HttpRequest request, IIntegrationEventStore events,
        ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        var (signature, rejection) = MercadoPagoWebhookSignature.Read(request);
        if (signature is null)
            return RejectSignature(request, loggers, rejection);
        if (!request.HasJsonContentType())
            return TypedResults.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        if (request.ContentLength > MaxBodyBytes)
            return TypedResults.StatusCode(StatusCodes.Status413PayloadTooLarge);

        var limit = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false } && (limit.MaxRequestBodySize is null || limit.MaxRequestBodySize > MaxBodyBytes))
            limit.MaxRequestBodySize = MaxBodyBytes;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var secret = request.HttpContext.RequestServices.GetService<MercadoPagoWebhookSecret>();
            var key = secret is null ? null : await secret.ReadAsync(deadline.Token);
            if (key is null)
                return Unavailable();
            if (!signature.Matches(key))
            {
                var diagnostics = request.HttpContext.RequestServices.GetService<MercadoPagoWebhookSignatureDiagnostics>();
                if (diagnostics is not null)
                    await diagnostics.CompareAsync(request, signature, key, deadline.Token);
                return RejectSignature(request, loggers, MercadoPagoWebhookSignatureRejection.SignatureMismatch);
            }

            var body = await request.ReadFromJsonAsync<NotificationBody>(JsonOptions, deadline.Token);
            var notification = ReadNotification(body, signature.ResourceId);
            if (notification is null)
                return TypedResults.BadRequest();

            var registered = await events.RegisterAsync(notification, deadline.Token);
            if (registered.Provider != Provider || registered.ResourceType != ResourceType ||
                registered.ResourceId != notification.ResourceId || registered.Action != notification.Action)
                return TypedResults.Conflict();

            return TypedResults.Ok();
        }
        catch (JsonException)
        {
            return TypedResults.BadRequest();
        }
        catch (BadHttpRequestException error)
        {
            return TypedResults.StatusCode(error.StatusCode);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Unavailable();
        }
        catch (Exception error) when (error is AmazonServiceException or AmazonClientException or HttpRequestException or InvalidOperationException)
        {
            return Unavailable();
        }
    }

    private static IResult RejectSignature(HttpRequest request, ILoggerFactory loggers,
        MercadoPagoWebhookSignatureRejection reason)
    {
        loggers.CreateLogger(nameof(MercadoPagoWebhookEndpoints)).LogWarning(
            "Webhook Mercado Pago recusado. Motivo: {Reason}. XSignature presente: {SignaturePresent}. XRequestId presente: {RequestIdPresent}.",
            reason.ToString(), request.Headers.ContainsKey(MercadoPagoWebhookSignature.SignatureHeader),
            request.Headers.ContainsKey(MercadoPagoWebhookSignature.RequestIdHeader));
        return TypedResults.Unauthorized();
    }

    private static ProviderNotification? ReadNotification(NotificationBody? body, string signedId)
    {
        if (body?.Type != ResourceType || body.Data?.Id != signedId ||
            body.Action is not { Length: > 6 } action || !action.StartsWith("order.", StringComparison.Ordinal) ||
            !MercadoPagoWebhookSignature.IsKeyPart(action))
            return null;

        if (body.Id.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            var eventId = ReadKeyPart(body.Id);
            return eventId is null ? null : new($"{Provider}:event:{eventId}", Provider, eventId, ResourceType, signedId, action);
        }

        var version = ReadKeyPart(body.Data.Version);
        return version is null ? null : new($"{Provider}:order:{signedId}:{action}:{version}", Provider, null,
            ResourceType, signedId, action);
    }

    private static string? ReadKeyPart(JsonElement field)
    {
        var value = field.ValueKind switch
        {
            JsonValueKind.String => field.GetString(),
            JsonValueKind.Number => field.GetRawText(),
            _ => null
        };
        return MercadoPagoWebhookSignature.IsKeyPart(value) &&
            (field.ValueKind != JsonValueKind.Number || value!.All(char.IsAsciiDigit))
            ? value : null;
    }

    private static IResult Unavailable() => TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable);

    private sealed record NotificationBody(string? Type, string? Action, JsonElement Id, NotificationData? Data);
    private sealed record NotificationData(string? Id, JsonElement Version);
}
