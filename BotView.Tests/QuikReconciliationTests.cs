using System.IO;
using BotView.Services.Integrations.Quik;
using Moq;
using QuikSharp.DataStructures;
using QuikSharp.DataStructures.Transaction;

namespace BotView.Tests;

public sealed class QuikReconciliationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly InstrumentKey Bond = MoexMarkets.Key("TQCB", "BOND");
    private static readonly TradingAccountContext Account = new("quik:localhost:34130", "F/A/C/2", "MOEX",
        TradingEnvironment.Production, TradingMarket.MoexBonds);

    /// <summary>Reopens a persisted unknown transaction only after matching an account-owned terminal row.</summary>
    [Fact]
    public void JournalSurvivesRestartAndReconcilesByNativeIdAndCategory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"botview-quik-{Guid.NewGuid():N}.json");
        try
        {
            var tx = new Transaction { ACTION = TransactionAction.NEW_STOP_ORDER };
            var writer = new QuikTransactionJournal(path);
            var id = writer.Begin(Account, Bond, tx);
            writer.Update(id, 17, null);

            var afterRestart = new QuikTransactionJournal(path);
            var regular = Order(OrderState.Open, "17");
            afterRestart.Reconcile(Account, Bond, [regular]);
            Assert.Throws<TradingServiceException>(() => afterRestart.Begin(Account, Bond, tx));

            var stop = regular with { Reference = regular.Reference with { Category = OrderCategory.Conditional } };
            afterRestart.Reconcile(Account, Bond, [stop]);
            Assert.NotEqual(Guid.Empty, afterRestart.Begin(Account, Bond, tx));
        }
        finally { File.Delete(path); }
    }

    /// <summary>Esc confirms the stop cancellation and only closes whole available lots.</summary>
    [Fact]
    public async Task EscWaitsForFinalCancellationAndClosesAvailableWholeLots()
    {
        var service = new Mock<ITradingService>();
        var opened = Order(OrderState.Open);
        var filled = Order(OrderState.Filled) with { FilledQuantity = 2, Reference = new OrderReference(Bond, "99") };
        var closes = 0;
        var cancellations = 0;
        service.SetupGet(s => s.Account).Returns(Account);
        service.SetupGet(s => s.CanExecuteTrades).Returns(true);
        service.Setup(s => s.FetchOpenOrdersAsync(Bond, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => cancellations == 0 ? [opened] : []);
        service.Setup(s => s.FetchOrderAsync(opened.Reference, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => opened with { State = cancellations == 0 ? OrderState.Open : OrderState.Canceled });
        service.Setup(s => s.CancelOrderAsync(opened.Reference, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => { cancellations++; return opened; });
        service.Setup(s => s.FetchPositionsAsync(Bond, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [new PositionSnapshot(Bond, PositionSide.Long, closes == 0 ? 2.5m : .5m, QuantityUnit.Lots)]);
        service.Setup(s => s.CreateMarketOrderAsync(It.IsAny<MarketOrderRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MarketOrderRequest order, CancellationToken _) =>
            {
                Assert.Equal(1, cancellations);
                Assert.Equal(2, order.Quantity);
                Assert.Equal(OrderSide.Sell, order.Side);
                Assert.True(order.CloseNetPosition);
                Assert.False(order.ReduceOnly);
                closes++;
                return filled;
            });
        await using var session = new TradingAccountSession(service.Object);

        var status = await session.ExitAsync(Bond, BookCommand.Flatten, _ => true, () => !Ct.IsCancellationRequested);

        Assert.Equal(1, closes);
        Assert.Contains("Остаток позиции", status);
        service.Verify(s => s.FetchOrderAsync(opened.Reference, It.IsAny<CancellationToken>()), Times.AtLeast(2));
    }

    /// <summary>Prevents an uncertain cancel from becoming a market close on the same listing.</summary>
    [Fact]
    public async Task EscDoesNotCloseAfterUnknownCancellation()
    {
        var service = new Mock<ITradingService>();
        var opened = Order(OrderState.Open);
        service.SetupGet(s => s.Account).Returns(Account);
        service.SetupGet(s => s.CanExecuteTrades).Returns(true);
        service.Setup(s => s.FetchOpenOrdersAsync(Bond, It.IsAny<CancellationToken>())).ReturnsAsync([opened]);
        service.Setup(s => s.FetchOrderAsync(opened.Reference, It.IsAny<CancellationToken>())).ReturnsAsync(opened);
        service.Setup(s => s.CancelOrderAsync(opened.Reference, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TradingServiceException(new TradingError("OutcomeUnknown", "Сверьте терминал")));
        await using var session = new TradingAccountSession(service.Object);

        await Assert.ThrowsAsync<TradingServiceException>(() =>
            session.ExitAsync(Bond, BookCommand.Flatten, _ => true, () => !Ct.IsCancellationRequested));

        service.Verify(s => s.CancelOrderAsync(opened.Reference, It.IsAny<CancellationToken>()), Times.Once);
        service.Verify(s => s.CreateMarketOrderAsync(It.IsAny<MarketOrderRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>Converts a close time in Moscow to UTC regardless of the workstation time zone.</summary>
    [Fact]
    public void CandleUsesExchangeTime()
    {
        var native = new QuikSharp.DataStructures.Candle
        {
            Datetime = new QuikDateTime { year = 2026, month = 12, day = 14, hour = 10 },
            Open = 97, High = 99, Low = 96, Close = 98, Volume = 12
        };

        var candle = QuikMarketDataProvider.MapCandle(native);

        Assert.Equal(new DateTimeOffset(2026, 12, 14, 7, 0, 0, TimeSpan.Zero), candle.OpenTimeUtc);
        Assert.Equal(12, candle.Volume);
    }

    /// <summary>Creates a detached order with the requested terminal state and optional transaction ID.</summary>
    private static OrderSnapshot Order(OrderState state, string? tx = null) =>
        new(new OrderReference(Bond, "42"), tx, OrderSide.Buy, OrderType.Limit, state, 2, 0, 2, 97,
            null, null, DateTimeOffset.UtcNow);
}
