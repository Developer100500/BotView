using BotView.Services.Integrations.Quik;
using BotView.ViewModels;
using Moq;

namespace BotView.Tests;

public sealed class AccountOverviewTests
{
    /// <summary>Reads untracked instruments and preserves successfully loaded sections on partial failure.</summary>
    [Fact]
    public async Task OverviewLoadsTheWholeProfileWithoutTrackingAnInstrument()
    {
        var profile = new TradingAccountProfile(Guid.NewGuid(), "QUIK", "quik", TradingEnvironment.Production,
            TradingMarket.MoexFutures, new QuikAccountOptions("127.0.0.1", 34130, "firm", "client", "account", 0));
        var accounts = new Mock<ITradingAccountStore>();
        accounts.Setup(s => s.Load()).Returns(new TradingAccountsSettings([profile],
            new Dictionary<string, Guid> { ["quik"] = profile.Id }));

        var service = new Mock<ITradingService>();
        var overview = service.As<IAccountOverviewSource>();
        var balance = new AccountSnapshot(QuikTradingService.Context(profile), [new AccountBalance("RUB", 0, 0, 0)],
            null, [new MarginSnapshot("RUB", InitialMargin: 500)], DateTimeOffset.UtcNow);
        service.Setup(s => s.FetchBalanceAsync(It.IsAny<CancellationToken>())).ReturnsAsync(balance);
        service.Setup(s => s.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var position = new PositionSnapshot(MoexMarkets.Key("SPBFUT", "SiZ6"), PositionSide.Short, 2, QuantityUnit.Contracts);
        var order = new OrderSnapshot(new OrderReference(MoexMarkets.Key("SPBFUT", "RIH7"), "42", OrderCategory.Conditional),
            null, OrderSide.Buy, OrderType.Stop, OrderState.Open, 1, 0, 1, null, null, null, DateTimeOffset.UtcNow);
        overview.Setup(s => s.FetchAccountPositionsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([position]);
        overview.SetupSequence(s => s.FetchAccountOrdersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([order])
            .ThrowsAsync(new TradingServiceException(new TradingError("Unavailable", "Заявки недоступны.")));

        using var keys = new InMemoryCredentialStore();
        await using var manager = new TradingSessionManager(accounts.Object, keys, (_, _) => service.Object);
        using var vm = new AccountOverviewViewModel(manager, "quik");

        await vm.RefreshAsync();

        Assert.Equal(profile, vm.SelectedProfile);
        Assert.Equal(position, Assert.Single(vm.Positions));
        Assert.Equal(order, Assert.Single(vm.Orders));
        Assert.Equal(0m, Assert.Single(vm.Balances).Total);
        Assert.Equal(500m, Assert.Single(vm.Margins).InitialMargin);

        await vm.RefreshAsync();

        Assert.Equal(order, Assert.Single(vm.Orders));
        Assert.Contains("предыдущего обновления", vm.OrdersStatus);
        Assert.Empty(vm.PositionsStatus);
        service.Verify(s => s.FetchInstrumentAsync(It.IsAny<InstrumentKey>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>Checks direction and contract units, and distinguishes missing bridge support from zero positions.</summary>
    [Fact]
    public void QuikFuturesRowsPreserveDirectionAndQuantity()
    {
        var rows = QuikBridge.ParseFuturesPositions("""
            [{"Security":"SiZ6","Quantity":-2,"AveragePrice":80000},
             {"Security":"RIH7","Quantity":3,"AveragePrice":101100},
             {"Security":"SIZ5","Quantity":0,"AveragePrice":0}]
            """);

        Assert.Collection(rows,
            shortPosition =>
            {
                Assert.Equal(MoexMarkets.Key("SPBFUT", "SiZ6"), shortPosition.Instrument);
                Assert.Equal(PositionSide.Short, shortPosition.Side);
                Assert.Equal(2, shortPosition.Quantity);
                Assert.Equal(QuantityUnit.Contracts, shortPosition.QuantityUnit);
            },
            longPosition =>
            {
                Assert.Equal(PositionSide.Long, longPosition.Side);
                Assert.Equal(3, longPosition.Quantity);
                Assert.Equal(101100, longPosition.AveragePrice);
            });
        Assert.Empty(QuikBridge.ParseFuturesPositions("[]"));
        Assert.Throws<TradingServiceException>(() => QuikBridge.ParseFuturesPositions("-1"));
    }
}
