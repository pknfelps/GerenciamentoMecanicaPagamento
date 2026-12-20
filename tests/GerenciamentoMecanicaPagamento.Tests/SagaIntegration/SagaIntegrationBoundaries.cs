using GerenciamentoMecanicaPagamento.Application;
using Catalog = GerenciamentoMecanicaCatalogoEstoque.Application.Reservations;
using Orders = GerenciamentoMecanicaOS.Application;
using OrdersData = GerenciamentoMecanicaOS.Infrastructure;
using OrdersModel = GerenciamentoMecanicaOS.Domain;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed partial class SagaIntegrationTests
{
    private sealed class OrderReferences(OrdersData.PostgreSqlOrderStore orders)
        : Orders.IAttendance, IOrderCustomerAccess, IOrderPaymentState
    {
        public Task<Orders.CustomerReference?> GetCustomerAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult<Orders.CustomerReference?>(new(id, "cliente-local", "Active", "Cliente local", "cliente@example.test"));

        public Task<Orders.VehicleReference?> GetVehicleAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult<Orders.VehicleReference?>(new(id, "cliente-local"));

        public async Task<OrderCustomerAccess> CheckAsync(Guid order, Guid customer, CancellationToken cancellationToken) =>
            (await orders.FindAsync(order, cancellationToken))?.CustomerId == customer
                ? OrderCustomerAccess.Allowed : OrderCustomerAccess.NotFound;

        public async Task<OrderPaymentState?> ReadPaymentStateAsync(Guid order, CancellationToken cancellationToken)
        {
            var state = await orders.FindAsync(order, cancellationToken);
            return state is null ? null : new(state.Status.ToString(), state.ApprovedQuoteVersion);
        }
    }

    private sealed class CatalogBridge(Catalog.IReservations reservations) : OrdersModel.IReservations, IReservationReader
    {
        public Catalog.IReservations Reservations => reservations;
        public bool WithholdQuoteRead { get; set; }
        public bool LoseNextLockResponse { get; set; }
        public int Reads { get; private set; }
        public List<Guid> LockOperations { get; } = [];

        public async Task<OrdersModel.ReservationResult> ApplyAsync(Guid orderId, OrdersModel.PendingReservation operation,
            CancellationToken cancellationToken)
        {
            var items = new Catalog.ReservationItems(operation.OperationId,
                operation.Services.Select(item => new Catalog.ItemQuantity(item.Id, item.Quantity)).ToArray(),
                operation.Materials.Select(item => new Catalog.ItemQuantity(item.Id, item.Quantity)).ToArray());
            var locking = operation.Request.Action == OrdersModel.ReservationAction.Lock;
            var result = locking ? await reservations.LockAsync(orderId, items) : await reservations.ReplaceAsync(orderId, items);
            Assert.That(result.Error, Is.Null);
            if (locking)
            {
                LockOperations.Add(operation.OperationId);
                if (LoseNextLockResponse)
                {
                    LoseNextLockResponse = false;
                    throw new TimeoutException("Resposta perdida após o commit do bloqueio.");
                }
            }
            return new(true);
        }

        public async Task<OrderReservation?> GetAsync(Guid orderId, CancellationToken cancellationToken)
        {
            Reads++;
            if (WithholdQuoteRead || await reservations.GetAsync(orderId) is not { } reservation)
                return null;

            return new(orderId, Enum.Parse<ReservationStatus>(reservation.Status.ToString()), reservation.LockOperationId,
                reservation.Services.Select(item => new ReservedService(item.ServiceId, item.Description,
                    item.Quantity, item.Hours, item.PricePerHour)).ToArray(),
                reservation.Materials.Select(item => new ReservedMaterial(item.MaterialId, item.Name,
                    item.Quantity, item.UnitPrice)).ToArray());
        }
    }

    private sealed class LocalProvider(TimeProvider clock) : IPaymentProvider
    {
        private readonly Dictionary<string, ProviderOrder> orders = new();
        public PaymentProviderFailureKind? NextCreationFailure { get; set; }
        public List<ProviderChargeRequest> Requests { get; } = [];

        public Task<ProviderOrder> CreateAsync(ProviderChargeRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (NextCreationFailure is { } failure)
            {
                NextCreationFailure = null;
                throw new PaymentProviderException(failure, "Resposta do provedor simulada.");
            }

            var resource = $"ORD-{request.ChargeId:N}";
            var pending = new ProviderOrder(resource, request.ExternalReference, "created", request.Amount, null, request.Currency,
                [new($"PAY-{request.ChargeId:N}", "created", request.Amount, request.Currency)],
                "qr-local", clock.GetUtcNow().AddMinutes(5));
            return Task.FromResult(orders.GetValueOrDefault(resource) ?? (orders[resource] = pending));
        }

        public Task<ProviderOrder> GetAsync(string resourceId, CancellationToken cancellationToken) =>
            Task.FromResult(orders[resourceId]);

        public void Expire(string resourceId)
        {
            var current = orders[resourceId];
            orders[resourceId] = current with { Status = "expired", Transactions = [current.Transactions.Single() with { Status = "expired" }] };
        }

        public void Credit(string resourceId)
        {
            var current = orders[resourceId];
            orders[resourceId] = current with
            {
                Status = "processed", PaidAmount = current.TotalAmount,
                Transactions = [current.Transactions.Single() with
                {
                    Status = "processed", StatusDetail = "accredited", ApprovedAt = clock.GetUtcNow()
                }]
            };
        }

        public Task<ProviderOrder> CancelAsync(string resourceId, string idempotencyKey, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task RefundAsync(string resourceId, string idempotencyKey, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
