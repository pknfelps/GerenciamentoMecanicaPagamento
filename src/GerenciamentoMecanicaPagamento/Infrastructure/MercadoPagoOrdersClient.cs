using Amazon.Runtime;
using GerenciamentoMecanica.Observability;
using Amazon.SecretsManager;
using GerenciamentoMecanicaPagamento.Application;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;

namespace GerenciamentoMecanicaPagamento.Infrastructure;

internal sealed class MercadoPagoOrdersClient(HttpClient http, IAmazonSecretsManager secrets,
    string secretId, string externalPosId, ILogger<MercadoPagoOrdersClient>? logger = null) : IPaymentProvider
{
    internal const string ClientName = "MercadoPagoOrders";
    public string ExternalPosId => externalPosId;
    private const string OrdersPath = "v1/orders";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    internal static void Register(IServiceCollection services, IConfiguration configuration, bool bdd = false)
    {
        var tokenSecretId = configuration["MercadoPago:AccessTokenSecretId"];
        var posId = configuration["MercadoPago:ExternalPosId"];
        if (string.IsNullOrWhiteSpace(tokenSecretId) && string.IsNullOrWhiteSpace(posId))
            return;
        if (string.IsNullOrWhiteSpace(tokenSecretId) || string.IsNullOrWhiteSpace(posId))
            throw new InvalidOperationException("Configure MercadoPago:AccessTokenSecretId e MercadoPago:ExternalPosId.");

        var baseAddress = bdd ? ReadBddAddress(configuration) : new Uri("https://api.mercadopago.com/");
        AwsRuntimeSecretStore.Register(services, configuration);
        services.AddHttpClient(ClientName, client =>
        {
            client.BaseAddress = baseAddress;
            client.Timeout = TimeSpan.FromSeconds(10);
            client.MaxResponseContentBufferSize = 256 * 1024;
        }).RedactLoggedHeaders(_ => true)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            })
            .AddTypedClient<IPaymentProvider>((client, provider) =>
                new MercadoPagoOrdersClient(client, provider.GetRequiredService<IAmazonSecretsManager>(), tokenSecretId, posId, provider.GetRequiredService<ILogger<MercadoPagoOrdersClient>>()));
    }

    private static Uri ReadBddAddress(IConfiguration configuration)
    {
        if (!Uri.TryCreate(configuration["MercadoPago:OrdersBaseUrl"], UriKind.Absolute, out var address) ||
            address.Scheme is not ("http" or "https") || address.AbsolutePath != "/" ||
            address.Query.Length != 0 || address.Fragment.Length != 0 || address.UserInfo.Length != 0)
            throw new InvalidOperationException("Configure MercadoPago:OrdersBaseUrl com a URL base do simulador no ambiente Bdd.");

        return address;
    }

    public Task<ProviderOrder> CreateAsync(ProviderChargeRequest request, CancellationToken cancellationToken) =>
        ObserveAsync("mercado_pago.create", () => CreateCoreAsync(request, cancellationToken), cancellationToken, request.ChargeId);
    public Task<ProviderOrder> GetAsync(string resourceId, CancellationToken cancellationToken) =>
        ObserveAsync("mercado_pago.read", () => GetCoreAsync(resourceId, cancellationToken), cancellationToken);
    public Task<ProviderOrder> CancelAsync(string resourceId, string idempotencyKey, CancellationToken cancellationToken) =>
        ObserveAsync("mercado_pago.cancel", () => CancelCoreAsync(resourceId, idempotencyKey, cancellationToken), cancellationToken);
    public Task RefundAsync(string resourceId, string idempotencyKey, CancellationToken cancellationToken) =>
        ObserveAsync("mercado_pago.refund", async () => { await RefundCoreAsync(resourceId, idempotencyKey, cancellationToken); return true; }, cancellationToken);

    private async Task<T> ObserveAsync<T>(string operation, Func<Task<T>> action, CancellationToken cancellationToken, Guid? chargeId = null)
    {
        try
        {
            var result = await action();
            OperationSignals.Record(operation, "succeeded", correlation: new(ChargeId: chargeId), logger: logger);
            return result;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            OperationSignals.Record(operation, "technical_failure", correlation: new(ChargeId: chargeId), logger: logger);
            throw;
        }
    }

    private async Task<ProviderOrder> CreateCoreAsync(ProviderChargeRequest charge, CancellationToken cancellationToken)
    {
        if (charge.ChargeId == Guid.Empty || charge.Currency != "BRL" ||
            charge.Amount <= 0m || decimal.Round(charge.Amount, 2) != charge.Amount)
            throw new PaymentProviderException(PaymentProviderFailureKind.Rejected,
                "A criação exige uma cobrança identificada em BRL com valor positivo de até duas casas decimais.");

        // The seller account determines the currency of QR orders.
        var amount = charge.Amount.ToString("F2", CultureInfo.InvariantCulture);
        using var request = new HttpRequestMessage(HttpMethod.Post, OrdersPath)
        {
            Content = JsonContent.Create(new
            {
                type = "qr",
                external_reference = charge.ExternalReference,
                total_amount = amount,
                config = new { qr = new { mode = "dynamic", external_pos_id = charge.ExternalPosId ?? externalPosId } },
                transactions = new { payments = new[] { new { amount } } }
            })
        };
        request.Headers.Add("X-Idempotency-Key", charge.IdempotencyKey);

        var order = await SendAsync(request, cancellationToken);
        if (order.ExternalReference != charge.ExternalReference || order.TotalAmount != charge.Amount ||
            order.Currency != charge.Currency || (order.Status == "created" && string.IsNullOrWhiteSpace(order.QrData)))
            throw Unavailable(request.Method);
        return order;
    }

    private async Task<ProviderOrder> GetCoreAsync(string resourceId, CancellationToken cancellationToken)
    {
        if (!IsOrderId(resourceId))
            throw new PaymentProviderException(PaymentProviderFailureKind.Rejected, "Informe um ID de order válido.");

        using var request = new HttpRequestMessage(HttpMethod.Get, $"{OrdersPath}/{resourceId}");
        var order = await SendAsync(request, cancellationToken);
        if (order.ResourceId != resourceId)
            throw new PaymentProviderException(PaymentProviderFailureKind.ResourceMismatch,
                "O Mercado Pago retornou uma order com ID diferente do solicitado.");
        return order;
    }

    private async Task<ProviderOrder> CancelCoreAsync(string resourceId, string idempotencyKey, CancellationToken cancellationToken)
    {
        if (!IsOrderId(resourceId) || string.IsNullOrWhiteSpace(idempotencyKey))
            throw new PaymentProviderException(PaymentProviderFailureKind.Rejected,
                "O cancelamento exige um ID de order e uma chave de idempotência.");

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{OrdersPath}/{resourceId}/cancel");
        request.Headers.Add("X-Idempotency-Key", idempotencyKey);
        var order = await SendAsync(request, cancellationToken);
        if (order.ResourceId != resourceId)
            throw new PaymentProviderException(PaymentProviderFailureKind.ResourceMismatch,
                "O Mercado Pago retornou uma order com ID diferente do solicitado.");
        return order;
    }

    private async Task RefundCoreAsync(string resourceId, string idempotencyKey, CancellationToken cancellationToken)
    {
        if (!IsOrderId(resourceId) || !Guid.TryParseExact(idempotencyKey, "D", out var operationId) || operationId == Guid.Empty)
            throw new PaymentProviderException(PaymentProviderFailureKind.Rejected,
                "A devolução exige um ID de order e uma chave de idempotência.");

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{OrdersPath}/{resourceId}/refund");
        request.Headers.Add("X-Idempotency-Key", idempotencyKey);
        using var response = await SendRequestAsync(request, cancellationToken);
    }

    private async Task<ProviderOrder> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await SendRequestAsync(request, cancellationToken);
        try
        {
            var order = await response.Content.ReadFromJsonAsync<OrderResponse>(JsonOptions, cancellationToken);
            return order is null ? throw Unavailable(request.Method) : MapOrder(order);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Unavailable(request.Method);
        }
        catch (Exception error) when (error is not PaymentProviderException &&
            error is HttpRequestException or IOException or JsonException or FormatException or OverflowException or ArgumentOutOfRangeException)
        {
            // The provider body and headers may contain sensitive data.
            throw Unavailable(request.Method);
        }
    }

    private async Task<HttpResponseMessage> SendRequestAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var token = await ReadAccessTokenAsync(cancellationToken);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        try
        {
            var response = await http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
                return response;

            var error = ResponseFailure(request.Method, response.StatusCode);
            response.Dispose();
            throw error;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Unavailable(request.Method);
        }
        catch (Exception error) when (error is not PaymentProviderException && error is HttpRequestException or IOException)
        {
            throw Unavailable(request.Method);
        }
    }

    private async Task<string> ReadAccessTokenAsync(CancellationToken cancellationToken)
    {
        string? token;
        try
        {
            token = await AwsRuntimeSecretStore.ReadAsync(secrets, secretId, cancellationToken);
        }
        catch (Exception error) when (error is AmazonServiceException or AmazonClientException or HttpRequestException ||
            error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new PaymentProviderException(PaymentProviderFailureKind.Temporary,
                "Falha ao obter a credencial do Mercado Pago.");
        }

        if (string.IsNullOrEmpty(token) || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or '~' or '+' or '/' or '=')))
            throw new PaymentProviderException(PaymentProviderFailureKind.Temporary,
                "O segredo do Mercado Pago deve conter o Access Token em texto puro.");
        return token;
    }

    private static ProviderOrder MapOrder(OrderResponse order)
    {
        if (!IsOrderId(order.Id) || string.IsNullOrWhiteSpace(order.ExternalReference) ||
            string.IsNullOrWhiteSpace(order.Status) || string.IsNullOrWhiteSpace(order.Currency) ||
            order.Type is not (null or "qr") || order.TotalAmount <= 0m)
            throw new JsonException();

        var payments = order.Transactions?.Payments ?? [];
        var transactions = payments.Select(payment =>
        {
            if (payment is null || string.IsNullOrWhiteSpace(payment.Id) ||
                string.IsNullOrWhiteSpace(payment.Status) || payment.Amount <= 0m)
                throw new JsonException();
            return new ProviderTransaction(payment.Id, payment.Status, payment.Amount, payment.Currency ?? order.Currency,
                payment.StatusDetail, payment.PaymentMethod?.Type, payment.DateApproved, payment.PaidAmount);
        }).ToArray();

        var paidAmount = order.TotalPaidAmount ?? order.PaidAmount;
        if (paidAmount is null && transactions is [var single])
            paidAmount = single.PaidAmount;
        // Conflicting reports cannot attest to the paid total; keep the credit available for review.
        if (order.PaidAmount is decimal reported && order.TotalPaidAmount is decimal total && reported != total)
        {
            if (order.Status != "processed")
                throw new JsonException();
            paidAmount = null;
        }

        var refunds = (order.Transactions?.Refunds ?? []).Select(refund =>
        {
            if (refund is null || string.IsNullOrWhiteSpace(refund.Id) || string.IsNullOrWhiteSpace(refund.TransactionId) ||
                string.IsNullOrWhiteSpace(refund.Status) || refund.Amount <= 0m)
                throw new JsonException();
            return new ProviderRefund(refund.Id, refund.TransactionId, refund.Amount, refund.Status);
        }).ToArray();

        DateTimeOffset? expiresAt = order.CreatedDate is DateTimeOffset created && order.ExpirationTime is { Length: > 0 } duration
            ? created.Add(XmlConvert.ToTimeSpan(duration))
            : null;
        return new(order.Id, order.ExternalReference, order.Status, order.TotalAmount, paidAmount, order.Currency,
            transactions, order.TypeResponse?.QrData, expiresAt, refunds, order.StatusDetail);
    }

    private static bool IsOrderId(string? id) =>
        !string.IsNullOrEmpty(id) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static PaymentProviderException ResponseFailure(HttpMethod method, HttpStatusCode status)
    {
        if ((int)status is < 400 or >= 500 || status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
            method == HttpMethod.Post && status == HttpStatusCode.Conflict ||
            method == HttpMethod.Get && status == HttpStatusCode.NotFound)
            return Unavailable(method, status);

        return new(PaymentProviderFailureKind.Rejected, "O Mercado Pago recusou a operação.", status);
    }

    private static PaymentProviderException Unavailable(HttpMethod method, HttpStatusCode? status = null) =>
        method == HttpMethod.Post
            ? new(PaymentProviderFailureKind.Uncertain, "O resultado da operação no Mercado Pago é incerto.", status)
            : new(PaymentProviderFailureKind.Temporary, "Não foi possível consultar a order no Mercado Pago.", status);

    private sealed record OrderResponse(string Id, string ExternalReference, string Status,
        decimal TotalAmount, string Currency,
        string? Type = null,
        decimal? PaidAmount = null,
        decimal? TotalPaidAmount = null,
        DateTimeOffset? CreatedDate = null, string? ExpirationTime = null, TypeResponse? TypeResponse = null,
        TransactionsResponse? Transactions = null, string? StatusDetail = null);

    private sealed record TypeResponse(string? QrData = null);
    private sealed record TransactionsResponse(PaymentResponse?[]? Payments = null, RefundResponse?[]? Refunds = null);
    private sealed record RefundResponse(string Id, string TransactionId, decimal Amount, string Status);

    private sealed record PaymentResponse(string Id, string Status,
        decimal Amount,
        decimal? PaidAmount = null,
        string? Currency = null, string? StatusDetail = null, PaymentMethodResponse? PaymentMethod = null,
        DateTimeOffset? DateApproved = null);

    private sealed record PaymentMethodResponse(string? Type = null);
}
