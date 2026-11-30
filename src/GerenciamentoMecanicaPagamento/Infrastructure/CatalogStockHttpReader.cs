using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using GerenciamentoMecanicaPagamento.Application;

namespace GerenciamentoMecanicaPagamento.Infrastructure;

internal sealed class CatalogStockHttpReader(HttpClient client, string tokenFile) : IReservationReader
{
    internal const string ClientName = "CatalogStockReservations";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.Strict,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    internal static void Register(IServiceCollection services, IConfiguration configuration)
    {
        var baseUrl = configuration["CatalogStock:BaseUrl"];
        var tokenPath = configuration["CatalogStock:ServiceAccountTokenFile"];
        if (string.IsNullOrWhiteSpace(baseUrl) && string.IsNullOrWhiteSpace(tokenPath))
            return;

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            string.IsNullOrWhiteSpace(tokenPath) || !Path.IsPathFullyQualified(tokenPath))
            throw new InvalidOperationException("Catálogo e Estoque exige URL base HTTPS e caminho absoluto do token de ServiceAccount.");

        services.AddHttpClient(ClientName, http =>
        {
            http.BaseAddress = uri;
            http.Timeout = TimeSpan.FromSeconds(2);
        })
            .RedactLoggedHeaders(_ => true)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
            .AddTypedClient<IReservationReader>((http, _) => new CatalogStockHttpReader(http, tokenPath));
    }

    public async Task<OrderReservation?> GetAsync(Guid orderId, CancellationToken cancellationToken)
    {
        try
        {
            var token = (await File.ReadAllTextAsync(tokenFile, cancellationToken)).Trim();
            if (token.Length == 0 || token.Any(char.IsWhiteSpace))
                throw new HttpRequestException("Token de Catálogo e Estoque indisponível.");

            using var request = new HttpRequestMessage(HttpMethod.Get, $"internal/reservations/{orderId:D}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;
            if (response.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException("Catálogo e Estoque recusou a leitura da reserva.", null, response.StatusCode);
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                throw InvalidResponse();

            var reservation = await response.Content.ReadFromJsonAsync<ReservationSnapshot>(JsonOptions, cancellationToken);
            if (reservation is null || reservation.OrderId != orderId || reservation.Services.Any(item => item is null) ||
                reservation.Materials.Any(item => item is null))
                throw InvalidResponse();

            var status = reservation.Status switch
            {
                "EDITABLE" => ReservationStatus.Editable,
                "LOCKED" => ReservationStatus.Locked,
                "COMPLETED" => ReservationStatus.Completed,
                "RELEASED" => ReservationStatus.Released,
                _ => throw InvalidResponse()
            };

            return new(reservation.OrderId, status, reservation.LockOperationId, reservation.Services, reservation.Materials);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException ||
            error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("Falha lendo a reserva de Catálogo e Estoque.");
        }
    }

    private static HttpRequestException InvalidResponse() =>
        new("Resposta de Catálogo e Estoque incompatível com a leitura da reserva.");

    private sealed record ReservationSnapshot(Guid OrderId, string Status, Guid? LockOperationId,
        ReservedService[] Services, ReservedMaterial[] Materials);
}
