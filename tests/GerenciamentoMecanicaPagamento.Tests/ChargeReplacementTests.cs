using System.Collections.Concurrent;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using GerenciamentoMecanicaPagamento.Infrastructure;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;
using Microsoft.Extensions.DependencyInjection;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed class ChargeReplacementTests : DynamoDbLocalTests
{
    private IPaymentLedger ledger = null!;
    private IQuoteStore quotes = null!;
    private readonly TimeProvider clock = TimeProvider.System;

    [OneTimeSetUp]
    public void SetUpLedger()
    {
        quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
        ledger = new DynamoDbPaymentLedger(Client, quotes, clock,
            new(ChargesTable, OrderChargeStateTable, PaymentsTable, EventsTable, ChargesByOrder));
    }

    [Test]
    public async Task TheCommandResumesTheSameReplacementAfterAnUncertainResult()
    {
        var previous = await SeedChargeAsync();
        var attempts = 0;
        var provider = new StubProvider((request, _) => Interlocked.Increment(ref attempts) == 1
            ? Task.FromException<ProviderOrder>(new PaymentProviderException(PaymentProviderFailureKind.Uncertain, "Timeout simulado."))
            : Task.FromResult(PayableOrder(request)));
        using var services = new ServiceCollection()
            .AddSingleton<IPaymentLedger>(ledger)
            .AddSingleton<IPaymentProvider>(provider)
            .AddSingleton<IOrderPaymentState>(new OrderStateStub(previous.OrderId, new("WaitingForPayment", previous.QuoteVersion)))
            .AddSingleton(clock)
            .BuildServiceProvider();
        var args = new[] { "--replace-charge", previous.ChargeId.ToString("D") };

        Assert.That(await ChargeReplacementCommand.RunAsync(args, services), Is.EqualTo(1));
        var waiting = (await ledger.FindCurrentChargeAsync(previous.OrderId))!;
        Assert.That(waiting.Status, Is.EqualTo(ChargeStatus.Creating));
        Assert.That(await ChargeReplacementCommand.RunAsync(args, services), Is.Zero);
        Assert.That(await ChargeReplacementCommand.RunAsync(args, services), Is.Zero);
        var finished = (await ledger.FindCurrentChargeAsync(previous.OrderId))!;
        Assert.Multiple(() =>
        {
            Assert.That(finished.ChargeId, Is.EqualTo(waiting.ChargeId).And.Not.EqualTo(previous.ChargeId));
            Assert.That(finished.ReplacesChargeId, Is.EqualTo(previous.ChargeId));
            Assert.That(finished.Status, Is.EqualTo(ChargeStatus.Pending));
            Assert.That(finished.QrData, Is.EqualTo("opaque-replacement-qr"));
        });
        var expected = new ProviderChargeRequest(waiting.ChargeId, previous.Amount, previous.Currency);
        Assert.That(expected.IdempotencyKey, Is.Not.EqualTo(previous.ChargeId.ToString("D")));
        Assert.That(provider.Requests, Is.EqualTo(new[] { expected, expected }));
        Assert.That((await ledger.ListChargesAsync(previous.OrderId)).Select(c => c.ChargeId),
            Is.EquivalentTo(new[] { previous.ChargeId, waiting.ChargeId }));
        Assert.That(await ledger.FindChargeAsync(previous.ChargeId), Is.EqualTo(previous));
    }

    [TestCase("WaitingForDelivery", 1)]
    [TestCase("WaitingForPayment", 2)]
    [TestCase("WaitingForPayment", null)]
    public async Task ReplacementRequiresTheSameApprovedVersionAndAnOrderAwaitingPayment(string status, int? version)
    {
        var previous = await SeedChargeAsync();
        var provider = new StubProvider((request, _) => Task.FromResult(PayableOrder(request)));
        var orders = new OrderStateStub(previous.OrderId, new(status, version));

        Assert.That(await ChargeReplacementCommand.ReplaceFailedAsync(previous.ChargeId, ledger, orders, provider, clock, default),
            Is.Null);
        Assert.That(provider.Requests, Is.Empty);
        Assert.That(await ledger.ListChargesAsync(previous.OrderId), Is.EqualTo(new[] { previous }));
    }

    [TestCase(ChargeStatus.Creating)]
    [TestCase(ChargeStatus.Pending)]
    [TestCase(ChargeStatus.Expired)]
    public async Task ReplacementCommandOnlyAcceptsADefinitiveCreationFailure(ChargeStatus status)
    {
        var previous = await SeedChargeAsync(status);
        var provider = new StubProvider((request, _) => Task.FromResult(PayableOrder(request)));
        var orders = new OrderStateStub(previous.OrderId, new("WaitingForPayment", previous.QuoteVersion));

        Assert.That(await ChargeReplacementCommand.ReplaceFailedAsync(previous.ChargeId, ledger, orders, provider, clock, default),
            Is.Null);
        Assert.That(provider.Requests, Is.Empty);
        Assert.That(await ledger.ListChargesAsync(previous.OrderId), Is.EqualTo(new[] { previous }));
    }

    [Test]
    public async Task BothConcurrentOperatorsConvergeOnOneReplacement()
    {
        var previous = await SeedChargeAsync();
        var calls = 0;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new StubProvider(async (request, cancellationToken) =>
        {
            if (Interlocked.Increment(ref calls) == 2)
                ready.TrySetResult();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return PayableOrder(request);
        });
        var orders = new OrderStateStub(previous.OrderId, new("WaitingForPayment", previous.QuoteVersion));

        Task<Charge?> Replace() =>
            ChargeReplacementCommand.ReplaceFailedAsync(previous.ChargeId, ledger, orders, provider, clock, default);
        var results = await Task.WhenAll(Replace(), Replace());
        var replacement = (await ledger.FindCurrentChargeAsync(previous.OrderId))!;
        Assert.That(results.Select(item => item?.ChargeId), Is.EqualTo(new[] { replacement.ChargeId, replacement.ChargeId }));
        Assert.That(results, Has.All.Property(nameof(Charge.Status)).EqualTo(ChargeStatus.Pending));
        Assert.That(replacement.ReplacesChargeId, Is.EqualTo(previous.ChargeId));
        Assert.That((await ledger.ListChargesAsync(previous.OrderId)).Select(c => c.ChargeId),
            Is.EquivalentTo(new[] { previous.ChargeId, replacement.ChargeId }));
        Assert.That(provider.Requests.Select(request => request.IdempotencyKey),
            Is.EqualTo(Enumerable.Repeat(replacement.ChargeId.ToString("D"), 2)));
    }

    private async Task<Charge> SeedChargeAsync(ChargeStatus status = ChargeStatus.CreationFailed)
    {
        var quote = new Quote(Guid.NewGuid(), 1, Guid.NewGuid(), clock.GetUtcNow(),
            [new(QuoteItemType.Service, Guid.NewGuid(), "Diagnóstico", 1, 27.80m, 27.80m)]);
        Assert.That(await quotes.TryIssueAsync(quote, null, default), Is.True);
        Assert.That(await quotes.TryDecideAsync(quote.Decide(Guid.NewGuid(), QuoteDecisionType.Approve, null,
            clock.GetUtcNow()), default), Is.True);
        var charge = (await ledger.StartChargeAsync(new(quote.OrderId, quote.Version, quote.LockOperationId)))!;
        if (status == ChargeStatus.Creating)
            return charge;
        var outcome = status == ChargeStatus.CreationFailed
            ? new ChargeProviderOutcome(status, FailureCode: "provider_http_400")
            : new ChargeProviderOutcome(status, "ORDPREVIOUS", QrData: "opaque-previous-qr");
        return (await ledger.RecordChargeOutcomeAsync(charge.ChargeId, outcome))!;
    }

    private static ProviderOrder PayableOrder(ProviderChargeRequest request) =>
        new("ORDREPLACEMENT", request.ExternalReference, "created", request.Amount, null, request.Currency,
            [], "opaque-replacement-qr");

    private sealed class OrderStateStub(Guid orderId, OrderPaymentState state) : IOrderPaymentState
    {
        public Task<OrderPaymentState?> ReadPaymentStateAsync(Guid id, CancellationToken cancellationToken)
        {
            Assert.That(id, Is.EqualTo(orderId));
            return Task.FromResult<OrderPaymentState?>(state);
        }
    }

    private sealed class StubProvider(Func<ProviderChargeRequest, CancellationToken, Task<ProviderOrder>> create) : IPaymentProvider
    {
        public ConcurrentQueue<ProviderChargeRequest> Requests { get; } = new();

        public Task<ProviderOrder> CreateAsync(ProviderChargeRequest request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request);
            return create(request, cancellationToken);
        }

        public Task<ProviderOrder> GetAsync(string resourceId, CancellationToken cancellationToken) =>
            throw new AssertionException("Consulta inesperada ao provedor simulado.");
    }
}
