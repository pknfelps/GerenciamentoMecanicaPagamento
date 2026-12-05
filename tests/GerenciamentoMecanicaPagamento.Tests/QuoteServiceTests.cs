using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed class QuoteServiceTests
{
    private readonly Guid orderId = Guid.NewGuid();
    private readonly Guid customerId = Guid.NewGuid();
    private readonly Guid lockId = Guid.NewGuid();
    private readonly Guid serviceId = Guid.NewGuid();
    private readonly Guid materialId = Guid.NewGuid();

    [Test]
    public async Task IssuanceUsesReservationValuesAndRoundsTheUnitBeforeCalculatingTotals()
    {
        var fixture = CreateFixture();
        var quote = await fixture.Service.IssueAsync(new(orderId, 1, lockId));

        Assert.That(quote.Currency, Is.EqualTo("BRL"));
        Assert.That(quote.Total, Is.EqualTo(38.10m));
        Assert.That(quote.Status, Is.EqualTo(QuoteStatus.AwaitingDecision));
        Assert.That(quote.IssuedAt, Is.EqualTo(fixture.Clock.Now));
        Assert.That(quote.Items[0], Is.EqualTo(new QuoteItem(QuoteItemType.Service, serviceId, "Troca de óleo",
            3, 10.02m, 30.06m, 1.25m, 8.012m)));
        Assert.That(quote.Items[1], Is.EqualTo(new QuoteItem(QuoteItemType.Material, materialId, "Óleo",
            2, 4.02m, 8.04m)));
        Assert.That(fixture.Store.IssuanceCount, Is.EqualTo(1));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task IssuanceAcceptsASingleResourceType(bool servicesOnly)
    {
        var fixture = CreateFixture();
        var reservation = fixture.Reader.Reservation!;
        fixture.Reader.Reservation = servicesOnly ? reservation with { Materials = [] } : reservation with { Services = [] };
        var quote = await fixture.Service.IssueAsync(new(orderId, 1, lockId));
        Assert.That(quote.Items.Single().Type, Is.EqualTo(servicesOnly ? QuoteItemType.Service : QuoteItemType.Material));
    }

    [Test]
    public async Task RepeatingAnIssuanceRecoversTheSavedPricesWithoutReadingTheReservationAgain()
    {
        var fixture = CreateFixture();
        var request = new IssueQuoteRequest(orderId, 1, lockId);
        var issued = await fixture.Service.IssueAsync(request);
        fixture.Reader.Reservation = null;
        fixture.Clock.Now = fixture.Clock.Now.AddMinutes(1);

        var replay = await fixture.Service.IssueAsync(request);

        Assert.That(replay, Is.SameAs(issued));
        Assert.That(fixture.Reader.Calls, Is.EqualTo(1));
        Assert.That(fixture.Store.IssuanceCount, Is.EqualTo(1));
        ExpectFailure(QuoteFailureKind.Conflict,
            () => fixture.Service.IssueAsync(request with { OperationId = Guid.NewGuid() }));
        Assert.That(fixture.Reader.Calls, Is.EqualTo(1));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task IssuanceCanResumeTheSameRequestAfterTheReservationBecomesAvailable(bool missing)
    {
        var fixture = CreateFixture();
        var request = new IssueQuoteRequest(orderId, 1, lockId);
        var locked = fixture.Reader.Reservation!;
        fixture.Reader.Reservation = missing
            ? null
            : locked with { Status = ReservationStatus.Editable, LockOperationId = null };

        ExpectFailure(QuoteFailureKind.InvalidReservation, () => fixture.Service.IssueAsync(request));
        Assert.That(await fixture.Store.FindLatestAsync(orderId, default), Is.Null);

        fixture.Reader.Reservation = locked;
        var issued = await fixture.Service.IssueAsync(request);

        Assert.Multiple(() =>
        {
            Assert.That(issued.Version, Is.EqualTo(request.QuoteVersion));
            Assert.That(issued.LockOperationId, Is.EqualTo(request.OperationId));
            Assert.That(issued.Status, Is.EqualTo(QuoteStatus.AwaitingDecision));
            Assert.That(fixture.Store.IssuanceCount, Is.EqualTo(1));
            Assert.That(fixture.Reader.Calls, Is.EqualTo(2));
        });
    }

    [TestCase(4, false)]
    [TestCase(5, true)]
    public async Task MaterialPriceMustRemainPositiveAfterRounding(int thousandths, bool accepted)
    {
        var fixture = CreateFixture();
        var reservation = fixture.Reader.Reservation!;
        fixture.Reader.Reservation = reservation with
        {
            Services = [],
            Materials = [reservation.Materials[0] with { UnitPrice = thousandths / 1000m }]
        };
        var request = new IssueQuoteRequest(orderId, 1, lockId);

        if (!accepted)
        {
            ExpectFailure(QuoteFailureKind.InvalidReservation, () => fixture.Service.IssueAsync(request));
            Assert.That(fixture.Store.IssuanceCount, Is.Zero);
            return;
        }

        var issued = await fixture.Service.IssueAsync(request);
        Assert.That(issued.Items.Single().UnitPrice, Is.EqualTo(0.01m));
        Assert.That(issued.Total, Is.EqualTo(0.02m));
    }

    [TestCase(QuoteDecisionType.Approve)]
    [TestCase(QuoteDecisionType.Reject)]
    public async Task FinalDecisionsPreventIssuingANewVersionEvenWithAnotherLock(QuoteDecisionType decision)
    {
        var fixture = CreateFixture();
        var issued = await fixture.Service.IssueAsync(new(orderId, 1, lockId));
        var decided = await fixture.Service.DecideAsync(new(orderId, issued.Version, customerId, decision));
        var nextLock = Guid.NewGuid();
        fixture.Reader.Reservation = fixture.Reader.Reservation! with { LockOperationId = nextLock };

        ExpectFailure(QuoteFailureKind.Conflict, () => fixture.Service.IssueAsync(new(orderId, 2, nextLock)));

        Assert.That(await fixture.Store.FindLatestAsync(orderId, default), Is.SameAs(decided));
        Assert.That(fixture.Store.IssuanceCount, Is.EqualTo(1));
        Assert.That(fixture.Reader.Calls, Is.EqualTo(1));
    }

    [TestCase("missing")]
    [TestCase("different order")]
    [TestCase("editable")]
    [TestCase("wrong lock")]
    [TestCase("empty")]
    [TestCase("duplicate")]
    [TestCase("invalid price")]
    public void InvalidReservationsCannotIssueQuotes(string problem)
    {
        var fixture = CreateFixture();
        var reservation = fixture.Reader.Reservation!;
        fixture.Reader.Reservation = problem switch
        {
            "missing" => null,
            "different order" => reservation with { OrderId = Guid.NewGuid() },
            "editable" => reservation with { Status = ReservationStatus.Editable, LockOperationId = null },
            "wrong lock" => reservation with { LockOperationId = Guid.NewGuid() },
            "empty" => reservation with { Services = [], Materials = [] },
            "duplicate" => reservation with { Services = [reservation.Services[0], reservation.Services[0]] },
            "invalid price" => reservation with { Materials = [reservation.Materials[0] with { UnitPrice = 0 }] },
            _ => throw new ArgumentOutOfRangeException(nameof(problem))
        };
        ExpectFailure(QuoteFailureKind.InvalidReservation, () => fixture.Service.IssueAsync(new(orderId, 1, lockId)));
        Assert.That(fixture.Store.IssuanceCount, Is.Zero);
    }

    [TestCase(QuoteDecisionType.Approve, QuoteStatus.Approved)]
    [TestCase(QuoteDecisionType.Reject, QuoteStatus.Rejected)]
    [TestCase(QuoteDecisionType.RequestChanges, QuoteStatus.ChangesRequested)]
    public async Task DecisionIsRecordedOnceAndReplayKeepsTheOriginalTime(QuoteDecisionType type, QuoteStatus status)
    {
        var fixture = CreateFixture();
        var issued = await fixture.Service.IssueAsync(new(orderId, 1, lockId));
        var comment = type == QuoteDecisionType.RequestChanges ? "Revisar as peças" : null;
        var request = new DecideQuoteRequest(orderId, 1, customerId, type, comment);
        var decided = await fixture.Service.DecideAsync(request);
        Assert.That(decided.Status, Is.EqualTo(status));
        Assert.That(decided.Decision, Is.EqualTo(new QuoteDecision(customerId, type, fixture.Clock.Now, comment)));
        Assert.That(decided.Items, Is.SameAs(issued.Items));
        Assert.That(decided.Total, Is.EqualTo(issued.Total));

        fixture.Clock.Now = fixture.Clock.Now.AddHours(1);
        Assert.That(await fixture.Service.DecideAsync(request), Is.SameAs(decided));
        var different = type == QuoteDecisionType.RequestChanges
            ? request with { Comment = "Alterar o serviço" }
            : request with { Type = type == QuoteDecisionType.Approve ? QuoteDecisionType.Reject : QuoteDecisionType.Approve };
        ExpectFailure(QuoteFailureKind.Conflict, () => fixture.Service.DecideAsync(different));
        Assert.That(fixture.Store.DecisionCount, Is.EqualTo(1));
    }

    [Test]
    public async Task OnlyTheActiveOwnerMayDecide()
    {
        var fixture = CreateFixture();
        await fixture.Service.IssueAsync(new(orderId, 1, lockId));

        var request = new DecideQuoteRequest(orderId, 1, customerId, QuoteDecisionType.Approve);
        ExpectFailure(QuoteFailureKind.NotFound,
            () => fixture.Service.DecideAsync(request with { CustomerId = Guid.NewGuid() }));
        ExpectFailure(QuoteFailureKind.NotFound,
            () => fixture.Service.DecideAsync(request with { QuoteVersion = 5 }));
        fixture.Access.Active = false;
        ExpectFailure(QuoteFailureKind.Forbidden, () => fixture.Service.DecideAsync(request));
        Assert.That(fixture.Store.DecisionCount, Is.Zero);
    }

    [Test]
    public async Task NewVersionRequiresRevisionAndAnUpdatedLockAndOnlyItCanBeDecided()
    {
        var fixture = CreateFixture();
        var first = await fixture.Service.IssueAsync(new(orderId, 1, lockId));
        var newLock = Guid.NewGuid();
        var next = new IssueQuoteRequest(orderId, 3, newLock);
        ExpectFailure(QuoteFailureKind.Conflict, () => fixture.Service.IssueAsync(next));

        var changes = new DecideQuoteRequest(orderId, 1, customerId, QuoteDecisionType.RequestChanges);
        await fixture.Service.DecideAsync(changes);
        ExpectFailure(QuoteFailureKind.Conflict, () => fixture.Service.IssueAsync(next with { OperationId = lockId }));

        var reservation = fixture.Reader.Reservation!;
        fixture.Reader.Reservation = reservation with
        {
            LockOperationId = newLock,
            Materials = [reservation.Materials[0] with { UnitPrice = 8m }]
        };
        var revised = await fixture.Service.IssueAsync(next);
        Assert.That(revised.Total, Is.EqualTo(46.06m));
        var previous = await fixture.Service.IssueAsync(new(orderId, 1, lockId));
        Assert.That(previous.Total, Is.EqualTo(first.Total));
        Assert.That(previous.Status, Is.EqualTo(QuoteStatus.ChangesRequested));
        ExpectFailure(QuoteFailureKind.Conflict, () => fixture.Service.DecideAsync(changes));
        Assert.That((await fixture.Service.DecideAsync(new(orderId, 3, customerId, QuoteDecisionType.Approve))).Status,
            Is.EqualTo(QuoteStatus.Approved));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ConcurrentDecisionsPersistOneResult(bool sameDecision)
    {
        var fixture = CreateFixture();
        await fixture.Service.IssueAsync(new(orderId, 1, lockId));
        fixture.Store.BeforeDecision = new RaceGate();
        var approve = new DecideQuoteRequest(orderId, 1, customerId, QuoteDecisionType.Approve);
        var other = sameDecision ? approve : approve with { Type = QuoteDecisionType.Reject };
        var results = await Task.WhenAll(TryDecideAsync(approve), TryDecideAsync(other));

        Assert.That(fixture.Store.DecisionCount, Is.EqualTo(1));
        if (sameDecision)
        {
            Assert.That(results[0].Quote, Is.Not.Null);
            Assert.That(results[1].Quote, Is.SameAs(results[0].Quote));
        }
        else
        {
            Assert.That(results.Count(result => result.Quote is not null), Is.EqualTo(1));
            Assert.That(results.Single(result => result.Failure is not null).Failure!.Kind, Is.EqualTo(QuoteFailureKind.Conflict));
        }

        async Task<(Quote? Quote, QuoteFailure? Failure)> TryDecideAsync(DecideQuoteRequest request)
        {
            try { return (await fixture.Service.DecideAsync(request), null); }
            catch (QuoteFailure failure) { return (null, failure); }
        }
    }

    [Test]
    public async Task ConcurrentIssuanceRecoversTheWinnerWithoutInsertingAnotherVersion()
    {
        var fixture = CreateFixture();
        fixture.Store.BeforeIssuance = new RaceGate();
        var request = new IssueQuoteRequest(orderId, 1, lockId);
        var quotes = await Task.WhenAll(fixture.Service.IssueAsync(request), fixture.Service.IssueAsync(request));

        Assert.That(quotes[0], Is.SameAs(quotes[1]));
        Assert.That(fixture.Store.IssuanceCount, Is.EqualTo(1));
    }

    [Test]
    public void CreateChargeUsesTheChargeIdAsTheProviderReferenceAndIdempotencyKey()
    {
        var request = new ProviderChargeRequest(Guid.NewGuid(), 24.95m, "BRL");
        Assert.That(request.ExternalReference, Is.EqualTo(request.ChargeId.ToString("D")));
        Assert.That(request.IdempotencyKey, Is.EqualTo(request.ExternalReference));
    }

    private Fixture CreateFixture() => new(
        new OrderReservation(orderId, ReservationStatus.Locked, lockId,
            [new(serviceId, "Troca de óleo", 3, 1.25m, 8.012m)], [new(materialId, "Óleo", 2, 4.015m)]),
        customerId);

    private static void ExpectFailure(QuoteFailureKind kind, Func<Task<Quote>> operation)
    {
        var failure = Assert.ThrowsAsync<QuoteFailure>(async () => await operation());
        Assert.That(failure!.Kind, Is.EqualTo(kind));
    }

    private sealed class Fixture
    {
        internal TestQuoteStore Store { get; } = new();
        internal TestReservationReader Reader { get; }
        internal TestOrderCustomerAccess Access { get; }
        internal TestClock Clock { get; } = new();
        internal QuoteService Service { get; }

        internal Fixture(OrderReservation reservation, Guid customerId)
        {
            Reader = new(reservation);
            Access = new(reservation.OrderId, customerId);
            Service = new(Store, Reader, Access, Clock);
        }
    }

    private sealed class TestQuoteStore : IQuoteStore
    {
        public Task<QuoteIssueStatus?> RegisterIssueRequestAsync(IssueQuoteRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<QuoteIssueClosure?> TryCloseIssueAsync(Guid orderId, Guid operationId, DateTimeOffset closedAt,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        private readonly Lock mutex = new();
        private readonly Dictionary<(Guid, int), Quote> quotes = [];
        internal int IssuanceCount { get; private set; }
        internal int DecisionCount { get; private set; }
        internal RaceGate? BeforeIssuance { get; set; }
        internal RaceGate? BeforeDecision { get; set; }

        public Task<Quote?> FindAsync(Guid id, int version, CancellationToken cancellationToken)
        {
            lock (mutex)
                return Task.FromResult(quotes.GetValueOrDefault((id, version)));
        }

        public Task<Quote?> FindLatestAsync(Guid id, CancellationToken cancellationToken)
        {
            lock (mutex)
                return Task.FromResult(Latest(id));
        }

        public async Task<bool> TryIssueAsync(Quote quote, int? expectedLatestVersion, CancellationToken cancellationToken, Guid? messageId = null)
        {
            if (BeforeIssuance is not null)
                await BeforeIssuance.WaitForBothAsync();
            lock (mutex)
            {
                var latest = Latest(quote.OrderId);
                if (latest?.Version != expectedLatestVersion ||
                    (latest is not null && latest.Status != QuoteStatus.ChangesRequested) ||
                    !quotes.TryAdd((quote.OrderId, quote.Version), quote))
                    return false;
                IssuanceCount++;
                return true;
            }
        }

        public async Task<bool> TryDecideAsync(Quote quote, CancellationToken cancellationToken)
        {
            if (BeforeDecision is not null)
                await BeforeDecision.WaitForBothAsync();
            lock (mutex)
            {
                var latest = Latest(quote.OrderId);
                if (latest?.Version != quote.Version || latest.Status != QuoteStatus.AwaitingDecision)
                    return false;
                quotes[(quote.OrderId, quote.Version)] = quote;
                DecisionCount++;
                return true;
            }
        }

        private Quote? Latest(Guid orderId) =>
            quotes.Values.Where(quote => quote.OrderId == orderId).OrderByDescending(quote => quote.Version).FirstOrDefault();
    }

    private sealed class RaceGate
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrivals;

        public Task WaitForBothAsync()
        {
            if (Interlocked.Increment(ref arrivals) == 2)
                ready.SetResult();
            return ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class TestReservationReader(OrderReservation reservation) : IReservationReader
    {
        private int calls;
        internal OrderReservation? Reservation { get; set; } = reservation;
        internal int Calls => calls;

        public Task<OrderReservation?> GetAsync(Guid orderId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(Reservation);
        }
    }

    private sealed class TestOrderCustomerAccess(Guid ownerOrderId, Guid ownerCustomerId) : IOrderCustomerAccess
    {
        internal bool Active { get; set; } = true;

        public Task<OrderCustomerAccess> CheckAsync(Guid orderId, Guid customerId, CancellationToken cancellationToken) =>
            Task.FromResult(orderId != ownerOrderId || customerId != ownerCustomerId
                ? OrderCustomerAccess.NotFound
                : Active ? OrderCustomerAccess.Allowed : OrderCustomerAccess.Inactive);
    }

    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 11, 28, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
