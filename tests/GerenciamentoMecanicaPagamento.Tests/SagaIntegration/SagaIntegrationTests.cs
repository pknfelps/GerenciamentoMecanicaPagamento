using Amazon.SQS.Model;
using Dapper;
using GerenciamentoMecanicaPagamento.Application;
using GerenciamentoMecanicaPagamento.Domain;
using GerenciamentoMecanicaPagamento.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Catalog = GerenciamentoMecanicaCatalogoEstoque.Application.Reservations;
using OrdersModel = GerenciamentoMecanicaOS.Domain;

namespace GerenciamentoMecanicaPagamento.Tests;

public sealed partial class SagaIntegrationTests
{
    [TestCase(QuoteDecisionType.Reject, "QuoteRejected", "ReservationReleased",
        Catalog.ReservationStatus.Released, OrdersModel.OrderStatus.Finished, "BudgetRejected", 5, 0)]
    [TestCase(QuoteDecisionType.RequestChanges, "QuoteChangesRequested", "ReservationReopened",
        Catalog.ReservationStatus.Editable, OrdersModel.OrderStatus.InDiagnosis, "ReservationReopened", 3, 2)]
    public async Task CustomerDecisionWaitsForTheReservationConfirmation(QuoteDecisionType decision, string decisionType,
        string confirmationType, Catalog.ReservationStatus reservationStatus, OrdersModel.OrderStatus finalStatus,
        string reason, int available, int reserved)
    {
        var (order, material) = await OpenOrderAsync();
        var quote = await IssueQuoteAsync(order);
        clock.Advance(TimeSpan.FromDays(30));
        Assert.That((await quotes.FindLatestAsync(order, default))?.Status, Is.EqualTo(QuoteStatus.AwaitingDecision));
        Assert.That((await StateAsync(order)).Status, Is.EqualTo(OrdersModel.OrderStatus.WaitingForApproval));
        Assert.That((await catalog.Reservations.GetAsync(order))?.Status, Is.EqualTo(Catalog.ReservationStatus.Locked));
        Assert.That(await BalanceAsync(material), Is.EqualTo((3, 2)));
        Assert.That(await PublishPaymentAsync(), Is.False);

        await pricing.DecideAsync(new(order, quote.Version, CustomerId, decision));
        Assert.That(await PublishPaymentAsync(), Is.True);
        var requested = await ReceiveCatalogAsync(order, decisionType);
        Assert.That(requested.Payload.GetProperty("lock_operation_id").GetGuid(), Is.EqualTo(quote.LockOperationId));
        Assert.That((await StateAsync(order)).Status, Is.EqualTo(OrdersModel.OrderStatus.WaitingForApproval));
        Assert.That((await catalog.Reservations.GetAsync(order))?.Status, Is.EqualTo(reservationStatus));

        await catalogQueue.SendAsync(requested.Body);
        await ReceiveCatalogAsync(order, decisionType);
        Assert.That(await BalanceAsync(material), Is.EqualTo((available, reserved)));
        await PublishCatalogAsync(confirmationType, ordersQueue);
        var confirmation = await ReceiveOrdersAsync(order, confirmationType);
        await ordersQueue.SendAsync(confirmation.Body);
        await ReceiveOrdersAsync(order, confirmationType);
        Assert.That((await StateAsync(order)).Status, Is.EqualTo(finalStatus));
        Assert.That(await HistoryAsync(order, reason), Is.EqualTo(1));
        TestContext.Out.WriteLine($"Decisão {decision}: ordem={order:D} operação={quote.LockOperationId:D} estado={finalStatus} saldo={available}/{reserved}");
    }

    [Test]
    public async Task ClosedIssuanceRedrivesWithoutChangingTheOriginalCompensation()
    {
        var (order, material) = await OpenOrderAsync();
        catalog.LoseNextLockResponse = true;
        var timeout = Assert.ThrowsAsync<OrdersModel.OrderFailure>(() => orders.CompleteDiagnosisAsync(order, default));
        Assert.That(timeout!.Kind, Is.EqualTo(OrdersModel.OrderFailureKind.Timeout));
        var operation = catalog.LockOperations.Single();
        Assert.That((await StateAsync(order)).Status, Is.EqualTo(OrdersModel.OrderStatus.InDiagnosis));
        Assert.That(await HistoryAsync(order, "DiagnosisCompleted"), Is.Zero);
        Assert.That((await catalog.Reservations.GetAsync(order))?.LockOperationId, Is.EqualTo(operation));

        await orders.CompleteDiagnosisAsync(order, default);
        Assert.That(catalog.LockOperations, Is.EqualTo(new[] { operation, operation }));
        Assert.That((await StateAsync(order)).Status, Is.EqualTo(OrdersModel.OrderStatus.WaitingForQuote));
        Assert.That(await HistoryAsync(order, "DiagnosisCompleted"), Is.EqualTo(1));

        catalog.WithholdQuoteRead = true;
        await PublishOrdersAsync("GenerateQuote", paymentQueue);
        var request = await ReceivePaymentAsync(order, "GenerateQuote", applied: false);
        Assert.That(request.Payload.GetProperty("operation_id").GetGuid(), Is.EqualTo(operation));
        for (var attempt = 2; attempt <= 5; attempt++)
            Assert.That((await ReceivePaymentAsync(order, "GenerateQuote", applied: false)).Id, Is.EqualTo(request.Id));
        var drained = await paymentQueue.Client.ReceiveMessageAsync(new ReceiveMessageRequest
        {
            QueueUrl = paymentQueue.QueueUrl, WaitTimeSeconds = 1, MaxNumberOfMessages = 1
        });
        Assert.That(drained.Messages, Is.Null.Or.Empty);
        Assert.That(await quotes.FindLatestAsync(order, default), Is.Null);

        string[] close = ["--compensate-quote", order.ToString("D"), operation.ToString("D")];
        Assert.That(await QuoteCompensationCommand.RunAsync(close, paymentServices), Is.Zero);
        Assert.That(await QuoteCompensationCommand.RunAsync(close, paymentServices), Is.Zero);
        Assert.That(await PublishPaymentAsync(), Is.True);
        Assert.That(await PublishPaymentAsync(), Is.False);
        var compensate = await ReceiveCatalogAsync(order, "CompensateQuote");
        Assert.That((await StateAsync(order)).Status, Is.EqualTo(OrdersModel.OrderStatus.WaitingForQuote));
        Assert.That((await catalog.Reservations.GetAsync(order))?.Status, Is.EqualTo(Catalog.ReservationStatus.Editable));
        Assert.That(await BalanceAsync(material), Is.EqualTo((3, 2)));

        await PublishCatalogAsync("ReservationCompensated", ordersQueue);
        var confirmed = await ReceiveOrdersAsync(order, "ReservationCompensated");
        Assert.That(confirmed.Payload.GetProperty("outcome").GetString(), Is.EqualTo("REOPENED"));
        Assert.That(confirmed.Payload.GetProperty("lock_operation_id").GetGuid(), Is.EqualTo(operation));
        Assert.That((await StateAsync(order)).Status, Is.EqualTo(OrdersModel.OrderStatus.InDiagnosis));

        var reads = catalog.Reads;
        catalog.WithholdQuoteRead = false;
        await paymentQueue.RedriveAsync(request.Body);
        Assert.That((await ReceivePaymentAsync(order, "GenerateQuote")).Id, Is.EqualTo(request.Id));
        await catalogQueue.SendAsync(compensate.Body);
        await ReceiveCatalogAsync(order, "CompensateQuote");
        await ordersQueue.SendAsync(confirmed.Body);
        await ReceiveOrdersAsync(order, "ReservationCompensated");
        Assert.That(catalog.Reads, Is.EqualTo(reads));
        Assert.That(await quotes.FindLatestAsync(order, default), Is.Null);
        Assert.That(await PublishPaymentAsync(), Is.False);
        await using var history = await ordersDb.OpenConnectionAsync();
        var references = await history.QueryAsync<(string Reason, int Version, Guid OperationId, Guid MessageId)>("""
            SELECT reason, quote_version, operation_id, message_id FROM order_status_history
            WHERE order_id = @Order AND reason IN ('DiagnosisCompleted', 'ReservationCompensated') ORDER BY sequence
            """, new { Order = order });
        Assert.That(references, Is.EqualTo(new[]
        {
            ("DiagnosisCompleted", 1, operation, request.Id),
            ("ReservationCompensated", 1, operation, confirmed.Id)
        }));
        Assert.That(await BalanceAsync(material), Is.EqualTo((3, 2)));
        Assert.That((await StateAsync(order)).Status, Is.EqualTo(OrdersModel.OrderStatus.InDiagnosis));
        TestContext.Out.WriteLine($"Compensação: ordem={order:D} operação={operation:D} GenerateQuote={request.Id:D} CompensateQuote={compensate.Id:D} ReservationCompensated={confirmed.Id:D} estado=InDiagnosis saldo=3/2");
    }

    [TestCase("expired")]
    [TestCase("rejected")]
    [TestCase("uncertain")]
    public async Task RepairConsumptionSurvivesPaymentWaitAndRecovery(string scenario)
    {
        var (order, material) = await OpenOrderAsync();
        var quote = await IssueQuoteAsync(order);
        await pricing.DecideAsync(new(order, quote.Version, CustomerId, QuoteDecisionType.Approve));
        Assert.That(await PublishPaymentAsync(), Is.True);
        await ReceiveOrdersAsync(order, "QuoteApproved");
        await orders.StartExecutionAsync(order, default);
        await orders.CompleteExecutionAsync(order, default);

        await PublishOrdersAsync("RepairCompleted", catalogQueue);
        await ReceiveCatalogAsync(order, "RepairCompleted");
        Assert.That(await ledger.FindCurrentChargeAsync(order), Is.Null);
        await PublishCatalogAsync("ReservationCompleted", paymentQueue);
        provider.NextCreationFailure = scenario switch
        {
            "rejected" => PaymentProviderFailureKind.Rejected,
            "uncertain" => PaymentProviderFailureKind.Uncertain,
            _ => null
        };
        var completed = await ReceivePaymentAsync(order, "ReservationCompleted", applied: scenario != "uncertain");
        var charge = (await ledger.FindCurrentChargeAsync(order))!;
        var initial = charge.ChargeId;
        Assert.That(await BalanceAsync(material), Is.EqualTo((3, 0)));
        Assert.That((await catalog.Reservations.GetAsync(order))?.Status, Is.EqualTo(Catalog.ReservationStatus.Completed));
        Assert.That((await StateAsync(order)).Status, Is.EqualTo(OrdersModel.OrderStatus.WaitingForPayment));
        Assert.That(await PublishPaymentAsync(), Is.False);

        if (scenario == "uncertain")
        {
            Assert.That(charge.Status, Is.EqualTo(ChargeStatus.Creating));
            Assert.That(await paymentInbox.ContainsAsync(completed.Id, default), Is.False);
            await ReceivePaymentAsync(order, "ReservationCompleted");
            charge = (await ledger.FindCurrentChargeAsync(order))!;
            Assert.That(charge.ChargeId, Is.EqualTo(initial));
            Assert.That(provider.Requests.Select(request => request.IdempotencyKey),
                Is.EqualTo(new[] { initial.ToString("D"), initial.ToString("D") }));
        }
        else
        {
            if (scenario == "expired")
            {
                Assert.That(charge.Status, Is.EqualTo(ChargeStatus.Pending));
                clock.Advance(TimeSpan.FromMinutes(6));
                Assert.That(charge.ExpiresAt, Is.LessThan(clock.GetUtcNow()));
                provider.Expire(charge.Provider.ResourceId!);
                await ObserveProviderAsync(charge);
                Assert.That((await ledger.FindChargeAsync(initial))?.Status, Is.EqualTo(ChargeStatus.Expired));
            }
            else
            {
                Assert.That(charge.Status, Is.EqualTo(ChargeStatus.CreationFailed));
                Assert.That(charge.Provider.ResourceId, Is.Null);
            }

            Assert.That((await StateAsync(order)).Status, Is.EqualTo(OrdersModel.OrderStatus.WaitingForPayment));
            Assert.That(await BalanceAsync(material), Is.EqualTo((3, 0)));
            Assert.That(await PublishPaymentAsync(), Is.False);
            Assert.That(await ChargeReplacementCommand.RunAsync(["--replace-charge", initial.ToString("D")], paymentServices), Is.Zero);
            charge = (await ledger.FindCurrentChargeAsync(order))!;
            Assert.That(charge.ReplacesChargeId, Is.EqualTo(initial));
            Assert.That(charge.ChargeId, Is.Not.EqualTo(initial));
        }

        Assert.That(charge.Status, Is.EqualTo(ChargeStatus.Pending));
        Assert.That(await PublishPaymentAsync(), Is.False);
        provider.Credit(charge.Provider.ResourceId!);
        await ObserveProviderAsync(charge);
        Assert.That((await ledger.FindChargeAsync(charge.ChargeId))?.Status, Is.EqualTo(ChargeStatus.Paid));
        Assert.That((await StateAsync(order)).Status, Is.EqualTo(OrdersModel.OrderStatus.WaitingForPayment));
        Assert.That(await PublishPaymentAsync(), Is.True);
        var confirmed = await ReceiveOrdersAsync(order, "PaymentConfirmed");
        Assert.That(confirmed.Payload.GetProperty("quote_version").GetInt32(), Is.EqualTo(quote.Version));
        Assert.That(confirmed.Payload.GetProperty("charge_id").GetGuid(), Is.EqualTo(charge.ChargeId));
        Assert.That((await StateAsync(order)).Status, Is.EqualTo(OrdersModel.OrderStatus.WaitingForDelivery));

        await paymentQueue.SendAsync(completed.Body);
        await ReceivePaymentAsync(order, "ReservationCompleted");
        await ordersQueue.SendAsync(confirmed.Body);
        await ReceiveOrdersAsync(order, "PaymentConfirmed");
        Assert.That(await HistoryAsync(order, "PaymentConfirmed"), Is.EqualTo(1));
        Assert.That(await BalanceAsync(material), Is.EqualTo((3, 0)));
        Assert.That(await PublishPaymentAsync(), Is.False);
        TestContext.Out.WriteLine($"Financeiro {scenario}: ordem={order:D} operação={quote.LockOperationId:D} inicial={initial:D} vigente={charge.ChargeId:D} PaymentConfirmed={confirmed.Id:D} estado=WaitingForDelivery saldo=3/0");
    }

    private async Task<Quote> IssueQuoteAsync(Guid order)
    {
        await orders.CompleteDiagnosisAsync(order, default);
        await PublishOrdersAsync("GenerateQuote", paymentQueue);
        await ReceivePaymentAsync(order, "GenerateQuote");
        var issued = (await quotes.FindLatestAsync(order, default))!;
        Assert.That(issued.Status, Is.EqualTo(QuoteStatus.AwaitingDecision));
        Assert.That((await StateAsync(order)).Status, Is.EqualTo(OrdersModel.OrderStatus.WaitingForQuote));
        Assert.That(await HistoryAsync(order, "QuoteIssued"), Is.Zero);
        Assert.That(await PublishPaymentAsync(), Is.True);
        await ReceiveOrdersAsync(order, "QuoteIssued");
        return issued;
    }

    private async Task ObserveProviderAsync(Charge charge)
    {
        var notice = await notices.RegisterAsync(new($"mercado-pago:event:{Guid.NewGuid():N}", "mercado-pago", null,
            "order", charge.Provider.ResourceId!, "order.updated"));
        var state = paymentServices.GetRequiredService<IOrderPaymentState>();
        await new NotificationProcessor(notices, provider, ledger, ledger, state, clock, logs.CreateLogger<NotificationProcessor>())
            .ProcessAsync(notice.EventKey, default);
        Assert.That((await notices.FindAsync(notice.EventKey))?.Status, Is.EqualTo(IntegrationEventStatus.Processed));
    }
}
