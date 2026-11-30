using GerenciamentoMecanicaPagamento.Application;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GerenciamentoMecanicaPagamento.Infrastructure;

internal sealed class OrderCustomerHttpAccess(
    IHttpClientFactory clients, string? ordersTokenFile, string? attendanceTokenFile) : IOrderCustomerAccess, IOrderPaymentState
{
    private const string OrdersClient = "OrdersOwnership";
    private const string AttendanceClient = "AttendanceCustomerStatus";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true
    };

    internal static void Register(IServiceCollection services, IConfiguration configuration)
    {
        var ordersTokenFile = AddClient(OrdersClient, "Orders");
        var attendanceTokenFile = AddClient(AttendanceClient, "Attendance");
        services.AddTransient(provider => new OrderCustomerHttpAccess(
            provider.GetRequiredService<IHttpClientFactory>(), ordersTokenFile, attendanceTokenFile));
        services.AddTransient<IOrderCustomerAccess>(provider => provider.GetRequiredService<OrderCustomerHttpAccess>());
        services.AddTransient<IOrderPaymentState>(provider => provider.GetRequiredService<OrderCustomerHttpAccess>());

        string? AddClient(string name, string section)
        {
            var baseUrl = configuration[$"{section}:BaseUrl"];
            var tokenFile = configuration[$"{section}:ServiceAccountTokenFile"];
            if (string.IsNullOrWhiteSpace(baseUrl) && string.IsNullOrWhiteSpace(tokenFile))
            {
                services.AddHttpClient(name);
                return null;
            }

            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
                string.IsNullOrWhiteSpace(tokenFile) || !Path.IsPathFullyQualified(tokenFile))
                throw new InvalidOperationException($"{section} exige URL base HTTPS e caminho absoluto do token de ServiceAccount.");

            services.AddHttpClient(name, client =>
            {
                client.BaseAddress = uri;
                client.Timeout = TimeSpan.FromSeconds(2);
                client.MaxResponseContentBufferSize = 64 * 1024;
            }).RedactLoggedHeaders(_ => true)
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
                {
                    AllowAutoRedirect = false,
                    UseCookies = false,
                    UseProxy = false
                });
            return tokenFile;
        }
    }

    public async Task<OrderCustomerAccess> CheckAsync(Guid orderId, Guid customerId, CancellationToken cancellationToken)
    {
        var ownership = await ReadAsync<Ownership>(OrdersClient, ordersTokenFile,
            $"internal/orders/{orderId:D}/ownership", cancellationToken);
        if (ownership is null)
            return OrderCustomerAccess.NotFound;
        if (ownership.OrderId != orderId || ownership.CustomerId == Guid.Empty)
            throw InvalidResponse();
        if (ownership.CustomerId != customerId)
            return OrderCustomerAccess.NotFound;

        var customers = await ReadAsync<Customer[]>(AttendanceClient, attendanceTokenFile,
            $"Customers?id={customerId:D}", cancellationToken);
        return customers switch
        {
            null or [] => OrderCustomerAccess.NotFound,
            [{ Status: "Active" } customer] when customer.Id == customerId => OrderCustomerAccess.Allowed,
            [{ Status: "Inactive" } customer] when customer.Id == customerId => OrderCustomerAccess.Inactive,
            _ => throw InvalidResponse()
        };
    }

    public async Task<OrderPaymentState?> ReadPaymentStateAsync(Guid orderId, CancellationToken cancellationToken)
    {
        var state = await ReadAsync<PaymentStateResponse>(OrdersClient, ordersTokenFile,
            $"internal/orders/{orderId:D}/payment-state", cancellationToken);
        if (state is null)
            return null;
        if (state.OrderId != orderId || string.IsNullOrWhiteSpace(state.Status) || state.ApprovedQuoteVersion is <= 0)
            throw InvalidResponse();

        return new(state.Status, state.ApprovedQuoteVersion);
    }

    private async Task<T?> ReadAsync<T>(string clientName, string? tokenFile, string path, CancellationToken cancellationToken)
        where T : class
    {
        if (tokenFile is null)
            throw new HttpRequestException("Validação de titularidade indisponível.");

        try
        {
            var token = (await File.ReadAllTextAsync(tokenFile, cancellationToken)).Trim();
            if (token.Length == 0 || token.Any(char.IsWhiteSpace))
                throw new HttpRequestException("Token de ServiceAccount indisponível.");

            using var client = clients.CreateClient(clientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;
            if (response.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException("Validação de titularidade indisponível.", null, response.StatusCode);
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                throw InvalidResponse();

            return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken) ?? throw InvalidResponse();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException ||
            error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("Validação de titularidade indisponível.");
        }
    }

    private static HttpRequestException InvalidResponse() =>
        new("Resposta incompatível com a validação de titularidade.");

    private sealed record Ownership([property: JsonPropertyName("order_id")] Guid OrderId,
        [property: JsonPropertyName("customer_id")] Guid CustomerId);

    private sealed record PaymentStateResponse([property: JsonPropertyName("order_id")] Guid OrderId, string Status,
        [property: JsonPropertyName("approved_quote_version")] int? ApprovedQuoteVersion);

    private sealed record Customer(Guid Id, string Status);
}
