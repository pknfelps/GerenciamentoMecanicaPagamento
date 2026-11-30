using GerenciamentoMecanicaPagamento.Domain;

namespace GerenciamentoMecanicaPagamento.Application;

public sealed class QuoteService(IQuoteStore quotes, IReservationReader reservations, IOrderCustomerAccess access, TimeProvider clock)
{
    public Task<Quote> IssueAsync(IssueQuoteRequest request, CancellationToken cancellationToken = default) =>
        IssueCoreAsync(quotes, reservations, clock, request, null, cancellationToken);

    internal static async Task<Quote> IssueCoreAsync(IQuoteStore quotes, IReservationReader reservations, TimeProvider clock,
        IssueQuoteRequest request, Guid? messageId, CancellationToken cancellationToken)
    {
        ValidateVersion(request.OrderId, request.QuoteVersion);
        if (request.OperationId == Guid.Empty)
            throw new QuoteFailure(QuoteFailureKind.InvalidRequest, "Informe a operação de bloqueio da reserva.");

        var existing = await quotes.FindAsync(request.OrderId, request.QuoteVersion, cancellationToken);
        if (existing is not null)
            return MatchIssuedQuote(existing, request.OperationId);

        var latest = await quotes.FindLatestAsync(request.OrderId, cancellationToken);
        if (latest?.Version == request.QuoteVersion)
            return MatchIssuedQuote(latest, request.OperationId);

        if (latest is not null &&
            (latest.Version > request.QuoteVersion || latest.Status != QuoteStatus.ChangesRequested ||
             latest.LockOperationId == request.OperationId))
            throw new QuoteFailure(QuoteFailureKind.Conflict, "A versão ou o bloqueio informado não permite uma nova emissão.");

        var reservation = await reservations.GetAsync(request.OrderId, cancellationToken);
        if (reservation is null || reservation.OrderId != request.OrderId ||
            reservation.Status != ReservationStatus.Locked || reservation.LockOperationId != request.OperationId)
            throw new QuoteFailure(QuoteFailureKind.InvalidReservation,
                "A reserva da OS precisa estar bloqueada pela operação informada.");

        var quote = BuildQuote(request, reservation, clock.GetUtcNow());
        if (await quotes.TryIssueAsync(quote, latest?.Version, cancellationToken, messageId))
            return quote;

        existing = await quotes.FindAsync(request.OrderId, request.QuoteVersion, cancellationToken);
        return existing is not null
            ? MatchIssuedQuote(existing, request.OperationId)
            : throw new QuoteFailure(QuoteFailureKind.Conflict, "A versão do orçamento mudou durante a emissão.");
    }

    public Task<Quote> DecideAsync(DecideQuoteRequest request, CancellationToken cancellationToken = default) =>
        DecideCoreAsync(quotes, access, clock, request, cancellationToken);

    internal static async Task<Quote> DecideCoreAsync(IQuoteStore quotes, IOrderCustomerAccess access, TimeProvider clock,
        DecideQuoteRequest request, CancellationToken cancellationToken)
    {
        ValidateVersion(request.OrderId, request.QuoteVersion);
        if (request.CustomerId == Guid.Empty || !Enum.IsDefined(request.Type) ||
            (request.Comment is not null && request.Type != QuoteDecisionType.RequestChanges))
            throw new QuoteFailure(QuoteFailureKind.InvalidRequest, "Informe o cliente e uma decisão válida.");

        switch (await access.CheckAsync(request.OrderId, request.CustomerId, cancellationToken))
        {
            case OrderCustomerAccess.NotFound:
                throw new QuoteFailure(QuoteFailureKind.NotFound, "Ordem não encontrada.");
            case OrderCustomerAccess.Inactive:
                throw new QuoteFailure(QuoteFailureKind.Forbidden, "O cadastro do cliente está inativo.");
            case OrderCustomerAccess.Allowed:
                break;
            default:
                throw new InvalidOperationException("Resultado inesperado na validação de titularidade.");
        }

        var current = await GetCurrentQuoteAsync(quotes, request, cancellationToken);
        var decided = current.Decide(request.CustomerId, request.Type, request.Comment, clock.GetUtcNow());
        if (ReferenceEquals(current, decided) || await quotes.TryDecideAsync(decided, cancellationToken))
            return decided;

        current = await GetCurrentQuoteAsync(quotes, request, cancellationToken);
        if (current.Decision is null)
            throw new QuoteFailure(QuoteFailureKind.Conflict, "O orçamento mudou durante o registro da decisão.");

        return current.Decide(request.CustomerId, request.Type, request.Comment, clock.GetUtcNow());
    }

    private static async Task<Quote> GetCurrentQuoteAsync(IQuoteStore quotes, DecideQuoteRequest request, CancellationToken cancellationToken)
    {
        var requested = await quotes.FindAsync(request.OrderId, request.QuoteVersion, cancellationToken);
        if (requested is null)
            throw new QuoteFailure(QuoteFailureKind.NotFound, "Versão do orçamento não encontrada.");

        var current = await quotes.FindLatestAsync(request.OrderId, cancellationToken);
        if (current?.Version == request.QuoteVersion)
            return current;

        throw new QuoteFailure(QuoteFailureKind.Conflict, "Somente a versão vigente pode receber a decisão.");
    }

    private static Quote MatchIssuedQuote(Quote existing, Guid operationId) =>
        existing.LockOperationId == operationId
            ? existing
            : throw new QuoteFailure(QuoteFailureKind.Conflict, "A versão já foi emitida para outro bloqueio.");

    private static Quote BuildQuote(IssueQuoteRequest request, OrderReservation reservation, DateTimeOffset issuedAt)
    {
        if (reservation.Services is null || reservation.Materials is null ||
            (reservation.Services.Count == 0 && reservation.Materials.Count == 0))
            throw new QuoteFailure(QuoteFailureKind.InvalidReservation, "A reserva precisa conter pelo menos um item.");

        HashSet<(QuoteItemType, Guid)> resources = [];
        List<QuoteItem> items = [];
        try
        {
            foreach (var service in reservation.Services)
            {
                if (service is null || service.Hours <= 0 || service.PricePerHour <= 0)
                    throw new QuoteFailure(QuoteFailureKind.InvalidReservation, "Serviço com horas ou preço por hora inválidos.");

                AddItem(QuoteItemType.Service, service.ServiceId, service.Description, service.Quantity,
                    service.Hours * service.PricePerHour, service.Hours, service.PricePerHour);
            }

            foreach (var material in reservation.Materials)
            {
                if (material is null)
                    throw new QuoteFailure(QuoteFailureKind.InvalidReservation, "Material inválido na reserva.");

                AddItem(QuoteItemType.Material, material.MaterialId, material.Name, material.Quantity, material.UnitPrice);
            }

            return new Quote(request.OrderId, request.QuoteVersion, request.OperationId, issuedAt, items);
        }
        catch (OverflowException)
        {
            throw new QuoteFailure(QuoteFailureKind.InvalidReservation, "Os valores da reserva excedem o limite de cálculo.");
        }

        void AddItem(QuoteItemType type, Guid id, string description, int quantity, decimal referencePrice,
            decimal? hours = null, decimal? hourlyRate = null)
        {
            var unitPrice = Math.Round(referencePrice, 2, MidpointRounding.AwayFromZero);
            if (id == Guid.Empty || string.IsNullOrWhiteSpace(description) || quantity <= 0 || unitPrice <= 0 ||
                !resources.Add((type, id)))
                throw new QuoteFailure(QuoteFailureKind.InvalidReservation, "A reserva contém um item inválido ou repetido.");

            items.Add(new(type, id, description, quantity, unitPrice, unitPrice * quantity, hours, hourlyRate));
        }
    }

    private static void ValidateVersion(Guid orderId, int version)
    {
        if (orderId == Guid.Empty || version <= 0)
            throw new QuoteFailure(QuoteFailureKind.InvalidRequest, "Informe a OS e uma versão de orçamento válida.");
    }
}
