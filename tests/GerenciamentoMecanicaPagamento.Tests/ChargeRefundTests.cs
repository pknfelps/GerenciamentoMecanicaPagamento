using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using GerenciamentoMecanicaPagamento.Infrastructure;
using GerenciamentoMecanicaPagamento.Infrastructure.DynamoDb;
using Microsoft.Extensions.DependencyInjection;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed class ChargeRefundTests : DynamoDbLocalTests
{
    private const string OriginalOrder = "ORD-ORIGINAL";
    private const string ExcessOrder = "ORD-EXCESS";
    private const string OriginalPayment = "PAY-ORIGINAL";
    private const string ExcessPayment = "PAY-EXCESS";
    private const string RefundId = "REF-EXCESS";
    private readonly TimeProvider clock = TimeProvider.System;
    private DynamoDbPaymentLedger ledger = null!;
    private DynamoDbIntegrationEventStore events = null!;
    private IQuoteStore quotes = null!;

    [OneTimeSetUp]
    public void SetUpLedger()
    {
        quotes = new DynamoDbQuoteStore(Client, QuotesTable, EventsTable);
        ledger = new DynamoDbPaymentLedger(Client, quotes, clock,
            new(ChargesTable, OrderChargeStateTable, PaymentsTable, EventsTable, ChargesByOrder));
        events = new DynamoDbIntegrationEventStore(Client, EventsTable, clock);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RetriesAnUncertainRefundWithTheStoredKeyAndConfirmsItOnlyWhenProcessed(bool confirmByNotification)
    {
        var (original, excess) = await SeedAsync();
        var form = "accredited";
        var posts = new List<string>();
        using var fixture = new MercadoPagoOrdersClientTests.Fixture(async (request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                Assert.That(request.RequestUri!.AbsolutePath, Is.EqualTo($"/v1/orders/{ExcessOrder}/refund"));
                Assert.That(request.Content, Is.Null);
                var key = request.Headers.GetValues("X-Idempotency-Key").Single();
                posts.Add(key);
                var prepared = await ledger.FindChargeAsync(excess.ChargeId);
                Assert.That(prepared?.Refund?.OperationId.ToString("D"), Is.EqualTo(key));
                if (posts.Count == 1)
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

                form = "processing";
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = JsonContent.Create(new { id = ExcessOrder, status = "refunded" })
                };
            }

            return request.RequestUri!.AbsolutePath.EndsWith(OriginalOrder, StringComparison.Ordinal)
                ? Response(original, OriginalPayment)
                : Response(excess, ExcessPayment, form);
        });
        using var services = new ServiceCollection().AddSingleton<IPaymentLedger>(ledger)
            .AddSingleton<IPaymentProvider>(fixture.Provider).BuildServiceProvider();
        var args = new[] { "--refund-charge", excess.ChargeId.ToString("D") };

        Assert.That(await ChargeRefundCommand.RunAsync(args, services), Is.EqualTo(1));
        var planned = (await ledger.FindChargeAsync(excess.ChargeId))!.Refund!;
        Assert.That(planned.ProviderRefundId, Is.Null);
        Assert.That(await ChargeRefundCommand.RunAsync(args, services), Is.EqualTo(1));
        Assert.That((await ledger.FindPaymentAsync(excess.ChargeId, ExcessPayment))?.Status, Is.EqualTo(PaymentStatus.ReviewRequired));
        Assert.That(await ChargeRefundCommand.RunAsync(args, services), Is.EqualTo(1));
        Assert.That(posts, Is.EqualTo(Enumerable.Repeat(planned.OperationId.ToString("D"), 2)));

        form = "refunded";
        if (confirmByNotification)
        {
            var notice = new ProviderNotification("mercado-pago:event:refund-test", "mercado-pago", "refund-test", "order",
                ExcessOrder, "order.refunded");
            await events.RegisterAsync(notice);
            var processor = new NotificationProcessor(events, fixture.Provider, ledger, ledger, new UnusedOrderState(), clock);
            await processor.ProcessAsync(notice.EventKey, default);
            Assert.That((await events.FindAsync(notice.EventKey))?.Status, Is.EqualTo(IntegrationEventStatus.Processed));
        }
        else
        {
            Assert.That(await ChargeRefundCommand.RunAsync(args, services), Is.Zero);
        }

        Assert.That(await ChargeRefundCommand.RunAsync(args, services), Is.Zero);
        var result = (await ledger.FindChargeAsync(excess.ChargeId))!;
        Assert.That(result.Status, Is.EqualTo(ChargeStatus.Refunded));
        Assert.That(result.Refund?.ProviderRefundId, Is.EqualTo(RefundId));
        Assert.That(result.Refund?.Amount, Is.EqualTo(excess.Amount));
        Assert.That(result.Refund?.OperationId, Is.EqualTo(planned.OperationId));
        Assert.That((await ledger.FindPaymentAsync(excess.ChargeId, ExcessPayment))?.Status, Is.EqualTo(PaymentStatus.Refunded));
        Assert.That(await ledger.FindChargeAsync(original.ChargeId), Is.EqualTo(original));
        Assert.That((await ledger.FindPaymentAsync(original.ChargeId, OriginalPayment))?.Status, Is.EqualTo(PaymentStatus.Approved));
        Assert.That(posts, Has.Count.EqualTo(2));
    }

    [TestCase("same-order")]
    [TestCase("same-transaction")]
    [TestCase("ambiguous-excess")]
    [TestCase("unverified-original")]
    [TestCase("partial-refund")]
    public async Task DoesNotRequestRefundWhenTheTwoDistinctCreditsCannotBeVerified(string scenario)
    {
        var (original, excess) = await SeedAsync(scenario == "same-order" ? OriginalOrder : ExcessOrder,
            scenario == "same-transaction" ? OriginalPayment : ExcessPayment);
        using var fixture = new MercadoPagoOrdersClientTests.Fixture((request, _) =>
        {
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Get));
            var current = request.RequestUri!.AbsolutePath.EndsWith(OriginalOrder, StringComparison.Ordinal);
            return Task.FromResult(current
                ? Response(original, scenario == "unverified-original" ? "PAY-OTHER" : OriginalPayment)
                : Response(excess, ExcessPayment, scenario switch
                {
                    "ambiguous-excess" => "ambiguous",
                    "partial-refund" => "partial-refund",
                    _ => "accredited"
                }));
        });

        Assert.That(await ChargeRefundCommand.RefundAsync(excess.ChargeId, ledger, fixture.Provider, default), Is.Null);
        Assert.That((await ledger.FindChargeAsync(excess.ChargeId))?.Refund, Is.Null);
        Assert.That(await ledger.FindChargeAsync(original.ChargeId), Is.EqualTo(original));
    }

    [TestCase("wrong-amount")]
    [TestCase("wrong-transaction")]
    [TestCase("unrequested")]
    public async Task OnlyFinalReceiptsMatchingTheStoredRefundCanCloseIt(string scenario)
    {
        var (original, excess) = await SeedAsync();
        if (scenario != "unrequested")
            Assert.That(await ledger.PrepareVerifiedRefundAsync(excess.ChargeId, ExcessPayment), Is.Not.Null);

        using var fixture = new MercadoPagoOrdersClientTests.Fixture((request, _) =>
        {
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Get));
            return Task.FromResult(Response(excess, ExcessPayment, "refunded",
                scenario == "wrong-transaction" ? "PAY-OTHER" : ExcessPayment,
                scenario == "wrong-amount" ? excess.Amount - 0.01m : excess.Amount));
        });

        Assert.That(await ChargeRefundCommand.RefundAsync(excess.ChargeId, ledger, fixture.Provider, default), Is.Null);
        Assert.That((await ledger.FindChargeAsync(excess.ChargeId))?.Refund?.ProviderRefundId, Is.Null);
        Assert.That((await ledger.FindPaymentAsync(excess.ChargeId, ExcessPayment))?.Status, Is.EqualTo(PaymentStatus.ReviewRequired));
        Assert.That(await ledger.FindChargeAsync(original.ChargeId), Is.EqualTo(original));
    }

    private async Task<(Charge Original, Charge Excess)> SeedAsync(string excessResource = ExcessOrder, string excessPayment = ExcessPayment)
    {
        var orderId = Guid.NewGuid();
        var quote = new Quote(orderId, 1, Guid.NewGuid(), clock.GetUtcNow(),
            [new(QuoteItemType.Service, Guid.NewGuid(), "Diagnóstico", 1, 27.80m, 27.80m)]);
        Assert.That(await quotes.TryIssueAsync(quote, null, default), Is.True);
        Assert.That(await quotes.TryDecideAsync(quote.Decide(Guid.NewGuid(), QuoteDecisionType.Approve, null, clock.GetUtcNow()), default),
            Is.True);
        var excess = (await ledger.StartChargeAsync(new(orderId, quote.Version, quote.LockOperationId)))!;
        excess = (await ledger.RecordChargeOutcomeAsync(excess.ChargeId, new(ChargeStatus.Expired, excessResource)))!;
        var original = (await ledger.ReplaceChargeAsync(new(orderId, excess.ChargeId, Guid.NewGuid(), true)))!;
        original = (await ledger.RecordChargeOutcomeAsync(original.ChargeId, new(ChargeStatus.Pending, OriginalOrder, "qr")))!;
        Assert.That((await ledger.RecordCreditAsync(original.ChargeId, Credit(original, OriginalPayment), OriginalPayment, true))?.Status,
            Is.EqualTo(PaymentStatus.Approved));
        Assert.That((await ledger.RecordCreditAsync(excess.ChargeId, Credit(excess, excessPayment), excessPayment, true))?.Status,
            Is.EqualTo(PaymentStatus.ReviewRequired));
        return ((await ledger.FindChargeAsync(original.ChargeId))!, excess);
    }

    private static ProviderOrder Credit(Charge charge, string paymentId) =>
        new(charge.Provider.ResourceId!, charge.ChargeId.ToString("D"), "processed", charge.Amount, charge.Amount, "BRL",
            [new(paymentId, "processed", charge.Amount, "BRL", "accredited")]);

    private static HttpResponseMessage Response(Charge charge, string payment, string form = "accredited",
        string? refundedPayment = null, decimal? amount = null)
    {
        var refund = form is "processing" or "refunded";
        var payments = new[] { payment }.Concat(form == "ambiguous" ? ["PAY-OTHER"] : Array.Empty<string>());
        return new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                id = charge.Provider.ResourceId, external_reference = charge.ChargeId.ToString("D"), type = "qr",
                status = form == "refunded" ? "refunded" : "processed",
                status_detail = form == "partial-refund" ? "partially_refunded" : form,
                total_amount = charge.Amount.ToString("F2", CultureInfo.InvariantCulture),
                total_paid_amount = charge.Amount.ToString("F2", CultureInfo.InvariantCulture), currency = "BRL",
                transactions = new
                {
                    payments = payments.Select(id => new
                    {
                        id, amount = charge.Amount, status = form == "refunded" ? "refunded" : "processed",
                        status_detail = form == "refunded" ? "refunded" : "accredited"
                    }).ToArray(),
                    refunds = refund ? new[]
                    {
                        new
                        {
                            id = RefundId, transaction_id = refundedPayment ?? payment, amount = amount ?? charge.Amount,
                            status = form == "refunded" ? "processed" : "processing"
                        }
                    } : null
                }
            })
        };
    }

    private sealed class UnusedOrderState : IOrderPaymentState
    {
        public Task<OrderPaymentState?> ReadPaymentStateAsync(Guid orderId, CancellationToken cancellationToken) =>
            throw new AssertionException("A devolução não consulta o estado operacional da OS.");
    }
}
