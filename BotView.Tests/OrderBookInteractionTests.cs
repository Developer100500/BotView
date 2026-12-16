using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BotView.ViewModels;
using BotView.Views;
using BotView.Windows;
using Moq;

namespace BotView.Tests;

public sealed class OrderBookInteractionTests
{
    /// <summary>Checks hover distances and exact click prices for the supplied grouping multiplier.</summary>
    [Theory]
    [InlineData(20)]
    [InlineData(50)]
    [InlineData(100)]
    public async Task HoverUsesRawQuotesAndPreservesRowPrice(int multiplier)
    {
        await using var fixture = new Fixture();
        await fixture.ReadyAsync();
        var book = fixture.Book;
        book.Multiplier = multiplier;
        Assert.Equal(multiplier, book.Multiplier);
        var rows = book.GetRows(30);
        var ask = rows.Single(r => r.Price == 101m);

        Assert.Equal("+0.969709%", book.HoverPercent(ask));
        Assert.Equal("-1.00%", book.HoverPercent(rows.Single(r => r.Price == 99m)));
        Assert.Equal("0.00%", book.HoverPercent(rows.Single(r => r.Price == 100m)));
        await book.ClickLevelAsync(ask);
        Assert.Equal(101m, decimal.Parse(book.PriceText, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Empty(fixture.Sent);
    }

    /// <summary>Checks one close per hedge leg and no mutation for another instrument.</summary>
    [Fact]
    public async Task EscapeClosesOnlyTheSelectedContract()
    {
        await using var fixture = new Fixture(true);
        await fixture.ReadyAsync();
        var key = fixture.Key;
        var session = await fixture.Manager.GetAsync(fixture.Profile.Id, TestContext.Current.CancellationToken);
        var requests = new List<MarketOrderRequest>();
        fixture.Adapter.Setup(s => s.FetchPositionsAsync(key, It.IsAny<CancellationToken>())).ReturnsAsync([
            new PositionSnapshot(key, PositionSide.Long, 5, QuantityUnit.Contracts),
            new PositionSnapshot(key, PositionSide.Short, 4, QuantityUnit.Contracts),
            new PositionSnapshot(key with { SecurityId = "ETH/USDT:USDT" }, PositionSide.Short, 20, QuantityUnit.Contracts)]);
        fixture.Adapter.Setup(s => s.CreateMarketOrderAsync(It.IsAny<MarketOrderRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MarketOrderRequest request, CancellationToken _) =>
            {
                requests.Add(request);
                return fixture.Order() with { State = OrderState.Filled };
            });

        await session.ExitAsync(key, BookCommand.CancelAll, _ => true, () => true);
        Assert.Empty(requests);
        var report = await session.ExitAsync(key, BookCommand.Flatten, _ => true, () => true);
        Assert.Contains("Long 5", report);
        Assert.Equal(2, requests.Count);
        Assert.All(requests, r => Assert.True(r.Instrument == key && r.ReduceOnly));
        Assert.Contains(requests, r => r.Quantity == 5 && r.Side == OrderSide.Sell && r.PositionSide == PositionSide.Long);
        Assert.Contains(requests, r => r.Quantity == 4 && r.Side == OrderSide.Buy && r.PositionSide == PositionSide.Short);
    }

    /// <summary>Opens and disposes twenty isolated views and checks the compact height and subscription count.</summary>
    [Fact]
    public void RepeatedBooksReleaseDepth()
    {
        OnSta(() =>
        {
            var subscription = new Mock<IOrderBookSubscription>();
            subscription.SetupGet(s => s.Current).Returns(new OrderBookUpdate(Book(), OrderBookConnection.Live, "Connected"));
            subscription.Setup(s => s.DisposeAsync()).Returns(ValueTask.CompletedTask);
            var feed = new Mock<IOrderBookService>();
            feed.Setup(s => s.SubscribeAsync("binance", "BTC/USDT", TradingEnvironment.Production, It.IsAny<CancellationToken>()))
                .ReturnsAsync(subscription.Object);

            for (var i = 0; i < 20; i++)
            {
                var window = new OrderBookWindow("binance", "BTC/USDT", feed.Object);
                var vm = (OrderBookViewModel)window.DataContext;
                vm.StartAsync().GetAwaiter().GetResult();
                vm.Refresh();
                var content = (FrameworkElement)window.Content;
                content.Measure(new Size(290, 760));
                content.Arrange(new Rect(0, 0, 290, 760));
                content.UpdateLayout();
                var ladder = (OrderBookLadderControl)window.FindName("Ladder");
                Assert.True(ladder.ActualHeight >= 38 * OrderBookLadderControl.RowHeight);
                window.Close();
                window.CleanupTask.GetAwaiter().GetResult();
            }

            subscription.Verify(s => s.DisposeAsync(), Times.Exactly(20));
        });
    }

    /// <summary>Exercises the shared draft, empty preset blocking and ungrouped best bid on a fake connection.</summary>
    [Fact]
    public async Task QuickEntryHonorsSlotAndArming()
    {
        await using var fixture = new Fixture();
        await fixture.ReadyAsync();
        var book = fixture.Book;
        var settings = new InstrumentCommandSettings { Quantities = [2, null, null, null, 5] };
        var command = new CommandInvocation(BookCommand.BestBuy, book.ConnectionId, fixture.Profile.Id,
            "Fake", fixture.Key, settings, 2);
        book.ApplySlot(settings);
        await book.QuickAsync(command, _ => false);
        Assert.Empty(fixture.Sent);
        book.MouseTrading = true;
        book.Multiplier = 10;
        await book.QuickAsync(command, _ => false);
        Assert.Equal(2, Assert.Single(fixture.Sent).Quantity);
        Assert.Equal(fixture.Update.Snapshot!.BestBid, fixture.Sent[0].Price);
        book.ApplySlot(settings with { SelectedVolume = 4 });
        Assert.Equal("5", book.AmountText);
        book.ApplySlot(settings with { SelectedVolume = 1 });
        Assert.Empty(book.AmountText);
        await book.QuickAsync(command, _ => false);
        Assert.Single(fixture.Sent);
    }

    /// <summary>Checks that an early release closes only the confirmed fill and a repeat cannot reopen.</summary>
    [Fact]
    public async Task HoldWaitsForFinalPartialFill()
    {
        await using var fixture = new Fixture(true);
        await fixture.ReadyAsync();
        var session = await fixture.Manager.GetAsync(fixture.Profile.Id, TestContext.Current.CancellationToken);
        var pending = new TaskCompletionSource<OrderSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<MarketOrderRequest>();
        fixture.Adapter.Setup(s => s.CreateMarketOrderAsync(It.IsAny<MarketOrderRequest>(), It.IsAny<CancellationToken>()))
            .Returns((MarketOrderRequest request, CancellationToken _) =>
            {
                requests.Add(request);
                return request.ReduceOnly ? Task.FromResult(fixture.Order() with
                {
                    State = OrderState.Filled, FilledQuantity = request.Quantity
                }) : pending.Task;
            });
        var entry = new MarketOrderRequest(fixture.Key, OrderSide.Buy, 5, false, PositionSide.Long);
        var hold = session.HoldAsync(entry);
        await session.HoldAsync(entry);
        session.Release(fixture.Key);
        session.Release(fixture.Key);
        Assert.Single(requests);
        fixture.Adapter.Setup(s => s.FetchPositionsAsync(fixture.Key, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PositionSnapshot(fixture.Key, PositionSide.Long, 2, QuantityUnit.Contracts)]);
        pending.SetResult(fixture.Order() with { State = OrderState.Canceled, FilledQuantity = 2 });
        await hold.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        Assert.Equal(2, requests.Count);
        Assert.True(requests[1].ReduceOnly);
        Assert.Equal(2, requests[1].Quantity);
        Assert.Equal(OrderSide.Sell, requests[1].Side);
    }

    /// <summary>Simulates activation, a read outage, a new extreme and one retracement exit for leg.</summary>
    [Theory]
    [InlineData(PositionSide.Long)]
    [InlineData(PositionSide.Short)]
    public async Task TrailingProfitWaitsForRetreat(PositionSide leg)
    {
        await using var fixture = new Fixture(true);
        await fixture.ReadyAsync();
        var key = fixture.Key;
        var session = await fixture.Manager.GetAsync(fixture.Profile.Id, TestContext.Current.CancellationToken);
        var direction = leg == PositionSide.Long ? 1 : -1;
        decimal last = 100;
        var exits = new List<MarketOrderRequest>();
        fixture.Adapter.Setup(s => s.FetchLastAsync(key, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => last == 0 ? throw new IOException("offline") : last);
        fixture.Adapter.Setup(s => s.FetchInstrumentAsync(key, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CryptoFutureInstrument
            {
                Key = key,
                Symbol = key.SecurityId,
                Name = "BTC",
                PriceStep = 1,
                Term = new FutureTerm.Perpetual()
            });
        fixture.Adapter.Setup(s => s.FetchPositionsAsync(key, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PositionSnapshot(key, leg, 3, QuantityUnit.Contracts, 100)]);
        fixture.Adapter.Setup(s => s.CreateMarketOrderAsync(It.IsAny<MarketOrderRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MarketOrderRequest request, CancellationToken _) =>
            {
                exits.Add(request);
                return fixture.Order() with { State = OrderState.Filled, FilledQuantity = 3 };
            });

        session.ArmProtection(key, new InstrumentCommandSettings
        {
            ProfitTrailing = new TrailingSettings { Enabled = true, Distance = 3 }
        });
        await session.ProtectAsync(key, (leg, true, 100 + direction * 10));
        last = 100 + direction * 10;
        await session.ProtectAsync(key);
        last = 0;
        Assert.Contains("приостановлено", await session.ProtectAsync(key));
        last = 100 + direction * 15;
        await session.ProtectAsync(key);
        Assert.Empty(exits);
        last = 100 + direction * 12;
        await session.ProtectAsync(key);
        await session.ProtectAsync(key);
        var exit = Assert.Single(exits);
        Assert.Null(exit.Trigger);
        Assert.True(exit.ReduceOnly);
        Assert.Equal(leg, exit.PositionSide);
        Assert.Equal(leg == PositionSide.Long ? OrderSide.Sell : OrderSide.Buy, exit.Side);
    }

    /// <summary>Checks full-leg protection replacement, idempotence and cancellation with no automatic rearm.</summary>
    [Fact]
    public async Task ProtectionReplacesOnlyChangedLevel()
    {
        await using var fixture = new Fixture(true);
        await fixture.ReadyAsync();
        var key = fixture.Key;
        var session = await fixture.Manager.GetAsync(fixture.Profile.Id, TestContext.Current.CancellationToken);
        var open = new List<OrderSnapshot>();
        var requests = new List<MarketOrderRequest>();
        fixture.Adapter.Setup(s => s.FetchLastAsync(key, It.IsAny<CancellationToken>())).ReturnsAsync(100m);
        fixture.Adapter.Setup(s => s.FetchInstrumentAsync(key, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CryptoFutureInstrument
            {
                Key = key,
                Symbol = key.SecurityId,
                Name = "BTC",
                PriceStep = 1,
                Term = new FutureTerm.Perpetual()
            });
        fixture.Adapter.Setup(s => s.FetchPositionsAsync(key, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PositionSnapshot(key, PositionSide.Long, 3, QuantityUnit.Contracts, 100)]);
        fixture.Adapter.Setup(s => s.FetchOpenOrdersAsync(key, It.IsAny<CancellationToken>())).ReturnsAsync(() => open.ToArray());
        fixture.Adapter.Setup(s => s.CreateMarketOrderAsync(It.IsAny<MarketOrderRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((MarketOrderRequest r, CancellationToken _) =>
            {
                requests.Add(r);
                var order = fixture.Order() with
                {
                    Reference = new OrderReference(key, requests.Count.ToString(), OrderCategory.Conditional),
                    Quantity = r.Quantity, PositionSide = r.PositionSide, Side = r.Side, Trigger = r.Trigger,
                    TakeProfit = r.TakeProfit, ReduceOnly = r.ReduceOnly
                };
                open.Add(order);
                return order;
            });
        fixture.Adapter.Setup(s => s.CancelOrderAsync(It.IsAny<OrderReference>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrderReference id, CancellationToken _) =>
            {
                open.RemoveAll(o => o.Reference == id);
                return fixture.Order() with { Reference = id, State = OrderState.Canceled };
            });
        session.ArmProtection(key, new InstrumentCommandSettings());
        await session.ProtectAsync(key, (PositionSide.Long, true, 110));
        await session.ProtectAsync(key, (PositionSide.Long, false, 90));
        await session.ProtectAsync(key, (PositionSide.Long, true, 120));
        await session.ProtectAsync(key);
        Assert.Equal(3, requests.Count);
        Assert.All(requests, r => Assert.True(r.Quantity == 3 && r.ReduceOnly));
        Assert.Equal(new decimal?[] { 90, 120 }, open.Select(o => o.Trigger));
        await session.ExitAsync(key, BookCommand.CancelAll, _ => true, () => true);
        await session.ProtectAsync(key);
        Assert.Empty(open);
        Assert.Equal(3, requests.Count);
    }

    /// <summary>Measures the same 280 by 640 ladder with a deterministic fake snapshot sequence on STA.</summary>
    [Fact]
    public void MeasureVisibleLadder()
    {
        if (Environment.GetEnvironmentVariable("BOTVIEW_BENCHMARK") is not { Length: > 0 } output)
            return;

        OnSta(() =>
        {
            var subscription = new Mock<IOrderBookSubscription>();
            var updates = Enumerable.Range(0, 64).Select(i => new OrderBookUpdate(Book() with
            {
                Bids = [new OrderBookLevel(100, i + 1)],
                Asks = [new OrderBookLevel(100.03m, 65 - i)]
            }, OrderBookConnection.Live, "Connected")).ToArray();
            int frame = 0;
            subscription.SetupGet(s => s.Current).Returns(() => updates[frame % updates.Length]);
            var feed = new Mock<IOrderBookService>();
            feed.Setup(s => s.SubscribeAsync("binance", "BTC/USDT", TradingEnvironment.Production, It.IsAny<CancellationToken>()))
                .ReturnsAsync(subscription.Object);
            var vm = new OrderBookViewModel("binance", "BTC/USDT", feed.Object);
            vm.StartAsync().GetAwaiter().GetResult();
            var ladder = new OrderBookLadderControl { DataContext = vm };
            ladder.Measure(new Size(280, 640));
            ladder.Arrange(new Rect(0, 0, 280, 640));
            var bitmap = new RenderTargetBitmap(280, 640, 96, 96, PixelFormats.Pbgra32);
            var timer = new System.Diagnostics.Stopwatch();
            long start = 0;

            for (; frame < 320; frame++)
            {
                if (frame == 64)
                {
                    start = GC.GetAllocatedBytesForCurrentThread();
                    timer.Start();
                }

                vm.Refresh();
                ladder.InvalidateVisual();
                ladder.UpdateLayout();
                bitmap.Render(ladder);
                bitmap.Clear();
            }

            timer.Stop();
            var bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            File.AppendAllText(output, $"{timer.Elapsed.TotalMilliseconds / 256:F3} ms, {bytes / 256} bytes/frame\n");
            vm.DisposeAsync().AsTask().GetAwaiter().GetResult();
        });
    }

    /// <summary>Checks both sides and every kind of empty depth without contacting an exchange.</summary>
    [Theory]
    [InlineData(OrderBookSide.Bid, true, 0)]
    [InlineData(OrderBookSide.Ask, true, 2)]
    [InlineData(OrderBookSide.Bid, false, 0)]
    [InlineData(OrderBookSide.Ask, false, 0)]
    public async Task MouseTradingUsesClickedPriceSideAndDraftOptions(OrderBookSide side, bool hasDepth, int amount)
    {
        await using var fixture = new Fixture(futures: true);
        await fixture.ReadyAsync();
        fixture.Book.MouseTrading = true;
        fixture.Book.PostOnly = true;
        fixture.Book.ReduceOnly = true;
        fixture.Book.PositionTarget = "Short";
        fixture.Book.AmountText = "2";
        var row = new OrderBookRow(101.25m, amount, 0, side, hasDepth, false, 0);

        await fixture.Book.ClickLevelAsync(row);

        var request = Assert.Single(fixture.Sent);

        Assert.Equal(side == OrderBookSide.Bid ? OrderSide.Buy : OrderSide.Sell, request.Side);
        Assert.Equal(101.25m, request.Price);
        Assert.Equal(2, request.Quantity);
        Assert.True(request.PostOnly);
        Assert.True(request.ReduceOnly);
        Assert.Equal(PositionSide.Short, request.PositionSide);
        Assert.True(fixture.Book.MouseTrading);
    }

    /// <summary>Quote Quantity is converted using the clicked bucket, not the old draft price.</summary>
    [Fact]
    public async Task QuoteBudgetUsesClickedGroupedPrice()
    {
        await using var fixture = new Fixture();
        await fixture.ReadyAsync();
        fixture.Book.Multiplier = 10;
        fixture.Book.PriceText = "100";
        fixture.Book.AmountText = "1";
        fixture.Book.QuantityCurrency = OrderQuantityCurrency.Quote;
        fixture.Book.AmountText = "50";
        fixture.Book.MouseTrading = true;

        await fixture.Book.ClickLevelAsync(Row(80.1m, OrderBookSide.Bid));

        var request = Assert.Single(fixture.Sent);

        Assert.Equal(80.1m, request.Price);
        Assert.Equal(.624m, request.Quantity);
        Assert.Equal("50", fixture.Book.AmountText);
    }

    /// <summary>Neutral spread and the ordinary click mode select a price without placing an order.</summary>
    [Fact]
    public async Task SpreadAndDisabledModeOnlySelectPrice()
    {
        await using var fixture = new Fixture();
        await fixture.ReadyAsync();

        Assert.False(fixture.Book.MouseTrading);
        await fixture.Book.ClickLevelAsync(Row(95, OrderBookSide.Bid));

        Assert.Equal("95", fixture.Book.PriceText);
        fixture.Book.MouseTrading = true;
        await fixture.Book.ClickLevelAsync(Row(100, OrderBookSide.Spread));

        Assert.Equal("100", fixture.Book.PriceText);
        Assert.Empty(fixture.Sent);
    }

    /// <summary>A delayed response, a double click and draft edits cannot duplicate or mutate a sent request.</summary>
    [Fact]
    public async Task InFlightAndDoubleClicksDoNotSendAgain()
    {
        await using var fixture = new Fixture();
        await fixture.ReadyAsync();
        var response = new TaskCompletionSource<OrderSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Adapter.Setup(s => s.CreateLimitOrderAsync(It.IsAny<LimitOrderRequest>(), It.IsAny<CancellationToken>()))
            .Returns((LimitOrderRequest request, CancellationToken _) =>
            {
                fixture.Sent.Add(request);

                return response.Task;
            });
        fixture.Book.MouseTrading = true;
        var sending = fixture.Book.ClickLevelAsync(Row(90, OrderBookSide.Bid));
        await fixture.Book.ClickLevelAsync(Row(110, OrderBookSide.Ask));

        Assert.Equal("90", fixture.Book.PriceText);
        fixture.Book.PriceText = "999";
        fixture.Book.AmountText = "999";
        await UntilAsync(() => fixture.Sent.Count == 1);
        response.SetResult(fixture.Order());
        await sending;
        await fixture.Book.ClickLevelAsync(Row(110, OrderBookSide.Ask), clickCount: 2);

        Assert.Single(fixture.Sent);
        Assert.Equal(90, fixture.Sent[0].Price);
        Assert.Equal(1, fixture.Sent[0].Quantity);
    }

    /// <summary>A settings update between draft preparation and dispatch invalidates the pending submit.</summary>
    [Fact]
    public async Task AccountRevisionChangeBeforeDispatchDoesNotSendAnOrder()
    {
        await using var fixture = new Fixture();
        await fixture.ReadyAsync();

        Assert.True(fixture.Book.CanTrade);
        var revision = fixture.Manager.Revision;

        fixture.Book.PropertyChanged += (_, _) =>
        {
            if (!fixture.Book.IsTradeEditable && fixture.Manager.Revision == revision)
            {
                fixture.Store.Save(fixture.Store.Settings);
            }
        };

        await fixture.Book.TradeAsync(OrderSide.Buy);

        Assert.Empty(fixture.Sent);
        Assert.False(fixture.Book.CanTrade);
        Assert.Contains("No order was sent", fixture.Book.TradeStatus);
    }

    /// <summary>A session bound to a different account, network or market cannot receive a book order.</summary>
    [Theory]
    [InlineData("account")]
    [InlineData("network")]
    [InlineData("market")]
    public async Task MismatchedAccountRouteDoesNotSendAnOrder(string difference)
    {
        await using var fixture = new Fixture();
        await fixture.ReadyAsync();
        var account = fixture.Adapter.Object.Account;
        fixture.Adapter.SetupGet(s => s.Account).Returns(difference switch
        {
            "account" => account with { ConnectionId = Guid.NewGuid().ToString() },
            "network" => account with { Environment = TradingEnvironment.Production },
            _ => account with { Market = TradingMarket.UsdtFutures }
        });

        Assert.False(fixture.Book.CanTrade);
        await fixture.Book.TradeAsync(OrderSide.Sell);

        Assert.Empty(fixture.Sent);
        Assert.Contains("does not match this order book", fixture.Book.TradeStatus);
    }

    /// <summary>An ambiguous result identifies the original order and remains visible during an automatic rebind.</summary>
    [Fact]
    public async Task UnknownOutcomeShowsHowToCheckTheOrderAndDoesNotResend()
    {
        await using var fixture = new Fixture();
        await fixture.ReadyAsync();
        fixture.Adapter.Setup(s => s.CreateLimitOrderAsync(It.IsAny<LimitOrderRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TradingServiceException(new TradingError("OutcomeUnknown", "Transport timed out.")));

        fixture.Book.MouseTrading = true;
        await fixture.Book.ClickLevelAsync(Row(90, OrderBookSide.Bid));

        Assert.Contains("Buy Limit 1 @ 90", fixture.Book.TradeStatus);
        Assert.Contains("BTC/USDT · Fake (binance, Testnet)", fixture.Book.TradeStatus);
        Assert.Contains("order outcome is unknown", fixture.Book.TradeStatus);
        Assert.Contains("Check Orders and Executions", fixture.Book.TradeStatus);
        Assert.True(fixture.Book.IsTradeEditable);

        fixture.Store.Save(fixture.Store.Settings);
        fixture.Book.Refresh();
        await fixture.ReadyAsync();

        Assert.Contains("order outcome is unknown", fixture.Book.TradeStatus);
        fixture.Adapter.Verify(s => s.CreateLimitOrderAsync(It.IsAny<LimitOrderRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>Missing fresh public prices, an invalid draft or retired keys must never initiate an order.</summary>
    [Theory]
    [InlineData("stale")]
    [InlineData("reconnecting")]
    [InlineData("missing")]
    [InlineData("quantity")]
    [InlineData("account")]
    public async Task UnavailableInputsBlockMouseOrdersWithoutDisarming(string failure)
    {
        await using var fixture = new Fixture();
        await fixture.ReadyAsync();
        fixture.Book.MouseTrading = true;

        if (failure == "stale")
            fixture.Update = fixture.Update with { Snapshot = fixture.Update.Snapshot! with { ReceivedAt = DateTimeOffset.UtcNow.AddSeconds(-30) } };
        if (failure == "reconnecting")
            fixture.Update = fixture.Update with { Connection = OrderBookConnection.Reconnecting };
        if (failure == "missing")
            fixture.Update = fixture.Update with { Snapshot = null };
        if (failure == "quantity")
            fixture.Book.AmountText = "0";
        if (failure == "account")
            fixture.Keys.Delete(fixture.Profile.Id);

        await fixture.Book.ClickLevelAsync(Row(90, OrderBookSide.Bid));

        Assert.Empty(fixture.Sent);
        Assert.NotEmpty(fixture.Book.TradeStatus);

        if (failure == "stale")
            Assert.Contains("no order-book update for 30.", fixture.Book.TradeStatus);
        if (failure == "reconnecting")
            Assert.Contains("feed is Reconnecting", fixture.Book.TradeStatus);
        if (failure == "missing")
            Assert.Contains("depth snapshot", fixture.Book.TradeStatus);

        Assert.True(fixture.Book.MouseTrading);
    }

    /// <summary>Fresh subscription data clears the block on the next explicit click, even before the UI timer runs.</summary>
    [Fact]
    public async Task FreshDepthAfterAPauseAllowsAnExplicitMouseOrder()
    {
        await using var fixture = new Fixture();
        await fixture.ReadyAsync();
        fixture.Book.MouseTrading = true;
        fixture.Update = fixture.Update with { Snapshot = fixture.Update.Snapshot! with { ReceivedAt = DateTimeOffset.UtcNow.AddSeconds(-30) } };
        fixture.Book.Refresh();
        await fixture.Book.ClickLevelAsync(Row(90, OrderBookSide.Bid));

        Assert.Empty(fixture.Sent);
        Assert.Contains("no order-book update", fixture.Book.TradeStatus);

        fixture.Update = fixture.Update with { Snapshot = fixture.Update.Snapshot! with { ReceivedAt = DateTimeOffset.UtcNow } };
        await fixture.Book.ClickLevelAsync(Row(90, OrderBookSide.Bid));

        Assert.Single(fixture.Sent);
        Assert.DoesNotContain("no order-book update", fixture.Book.TradeStatus);
    }

    /// <summary>Market cannot arm mouse trading; account changes and reconnects retain the explicit choice.</summary>
    [Fact]
    public async Task ModeDisarmsOnAccountOrOrderTypeChange()
    {
        await using var fixture = new Fixture();
        await fixture.ReadyAsync();
        fixture.Book.MouseTrading = true;
        fixture.Book.SelectedAccount = null;

        Assert.False(fixture.Book.MouseTrading);
        fixture.Book.SelectedAccount = fixture.Profile;
        await fixture.ReadyAsync();

        Assert.False(fixture.Book.MouseTrading);

        using (var keys = new AccountCredentials("replacement", "fake")) fixture.Keys.Write(fixture.Profile.Id, keys);

        fixture.Book.Refresh();
        await fixture.ReadyAsync();

        Assert.False(fixture.Book.MouseTrading);
        fixture.Book.SelectedOrderType = OrderType.Market;

        Assert.False(fixture.Book.MouseTrading);
        Assert.False(fixture.Book.CanSelectMouseTrading);
        fixture.Book.MouseTrading = true;

        Assert.False(fixture.Book.MouseTrading);
        fixture.Book.SelectedOrderType = OrderType.Limit;

        Assert.False(fixture.Book.MouseTrading);
    }

    /// <summary>An order window keeps shared state and cancellation after its originating book closes.</summary>
    [Fact]
    public async Task OrdersRemainIndependentAndCancelAFrozenBatch()
    {
        await using var fixture = new Fixture();
        var open = new List<OrderSnapshot> { fixture.Order() };
        fixture.Adapter.Setup(s => s.FetchOpenOrdersAsync(fixture.Key, It.IsAny<CancellationToken>())).ReturnsAsync(() => open.ToArray());
        fixture.Adapter.Setup(s => s.FetchMyTradesAsync(fixture.Key, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new ExecutionSnapshot("fill", fixture.Order().Reference, OrderSide.Buy, .25m, 100, DateTimeOffset.UtcNow, new(.01m, "USDT")) });
        await fixture.ReadyAsync();
        fixture.Adapter.Setup(s => s.CancelOrderAsync(It.IsAny<OrderReference>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((OrderReference reference, CancellationToken _) => fixture.Order() with { Reference = reference, State = OrderState.Canceled });
        using var orders = new AccountOrdersViewModel(fixture.Manager, fixture.Profile, fixture.Key);
        await orders.BindAsync();
        await fixture.Book.DisposeAsync();
        await UntilAsync(() =>
        {
            orders.Refresh();

            return orders.Orders.Count == 1 && orders.Executions.Count == 1;
        });
        orders.SelectedOrder = orders.Orders[0];

        Assert.True(orders.CancelSelectedCommand.CanExecute(null));
        Assert.Equal(fixture.Profile.Id, orders.Profile.Id);
        orders.ConfirmCancelAllAsync = batch =>
        {
            Assert.Single(batch.Orders);
            Assert.Equal(fixture.Profile.Environment, batch.Account.Environment);
            open.Add(fixture.Order() with { Reference = new(fixture.Key, "new") });

            return Task.FromResult(true);
        };

        await orders.CancelAllAsync();

        fixture.Adapter.Verify(s => s.CancelOrderAsync(It.Is<OrderReference>(r => r.ExchangeOrderId == "1"), It.IsAny<CancellationToken>()), Times.Once);
        fixture.Adapter.Verify(s => s.CancelOrderAsync(It.Is<OrderReference>(r => r.ExchangeOrderId == "new"), It.IsAny<CancellationToken>()), Times.Never);
        orders.Dispose();
        fixture.Adapter.Verify(s => s.DisposeAsync(), Times.Never);
    }

    /// <summary>Replacing keys reuses the pinned profile; removing it clears rows and disables cancellation.</summary>
    [Fact]
    public async Task OrdersRebindOriginalProfileAndRejectDeletedProfile()
    {
        await using var fixture = new Fixture();
        using var orders = new AccountOrdersViewModel(fixture.Manager, fixture.Profile, fixture.Key);
        await orders.BindAsync();

        Assert.True(orders.CancelAllCommand.CanExecute(null));

        using (var keys = new AccountCredentials("replacement", "fake")) fixture.Keys.Write(fixture.Profile.Id, keys);

        orders.Refresh();
        await UntilAsync(() =>
        {
            orders.Refresh();

            return orders.CancelAllCommand.CanExecute(null);
        });

        Assert.Equal(2, fixture.Connections);
        fixture.Store.Save(new([], new Dictionary<string, Guid>()));
        orders.Refresh();

        Assert.Empty(orders.Orders);
        Assert.False(orders.CancelAllCommand.CanExecute(null));
        Assert.Contains("original account", orders.ConnectionStatus);
    }

    /// <summary>Exercises actual ladder hit testing in all columns and renders the compact minimum-size layout.</summary>
    [Fact]
    public void CompactWindowHasClickableColumnsAndBoundedSelectors()
    {
        OnSta(() =>
        {
            var subscription = new Mock<IOrderBookSubscription>();
            subscription.SetupGet(s => s.Current).Returns(new OrderBookUpdate(Book(), OrderBookConnection.Live, "Connected"));
            var feed = new Mock<IOrderBookService>();
            feed.Setup(s => s.SubscribeAsync("binance", "BTC/USDT", TradingEnvironment.Production, It.IsAny<CancellationToken>()))
                .ReturnsAsync(subscription.Object);
            var window = new OrderBookWindow("binance", "BTC/USDT", feed.Object);
            var vm = (OrderBookViewModel)window.DataContext;
            vm.StartAsync().GetAwaiter().GetResult();
            vm.Refresh();
            var content = (FrameworkElement)window.Content;
            content.Measure(new Size(320, 440));
            content.Arrange(new Rect(0, 0, 320, 440));
            content.UpdateLayout();
            var ladder = (OrderBookLadderControl)window.FindName("Ladder");
            var actions = (FrameworkElement)window.FindName("TradeActions");

            Assert.True(actions.TransformToAncestor(content).Transform(new Point(0, actions.ActualHeight)).Y <= 440);
            var bitmap = new RenderTargetBitmap(320, 440, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(content);

            Assert.True(ladder.ActualHeight >= 4 * OrderBookLadderControl.RowHeight);
            var price = vm.GetRows((int)(ladder.ActualHeight / OrderBookLadderControl.RowHeight))[0].Price;

            foreach (var column in new[] { .17, .51, .84 })
            {
                vm.PriceText = "";
                ladder.ClickAtAsync(new Point(ladder.ActualWidth * column, 5), 1).GetAwaiter().GetResult();

                Assert.Equal(price.ToString(System.Globalization.CultureInfo.InvariantCulture), vm.PriceText);
            }

            Assert.True(((ComboBox)window.FindName("VolumeCurrencySelector")).Width <= 140);
            Assert.True(((ComboBox)window.FindName("AccountSelector")).ActualWidth <= 240);
            Assert.Null(FindVisual<DataGrid>(content));
            ((Expander)window.FindName("DepthSettings")).IsExpanded = true;
            content.UpdateLayout();

            Assert.True(ladder.ActualHeight >= 4 * OrderBookLadderControl.RowHeight);
            Assert.True(actions.TransformToAncestor(content).Transform(new Point(0, actions.ActualHeight)).Y <= 440);
            ((Expander)window.FindName("DepthSettings")).IsExpanded = false;
            content.UpdateLayout();

            if (Environment.GetEnvironmentVariable("BOTVIEW_COMPACT_PREVIEW") is { Length: > 0 } path)
            {
                using var output = File.Create(path);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                encoder.Save(output);
            }

            window.Close();
            window.CleanupTask.GetAwaiter().GetResult();
        });
    }

    /// <summary>Loads the standalone overview with its shared resources at the supported minimum size.</summary>
    [Fact]
    public void AccountOverviewWindowShowsThreeSections()
    {
        OnSta(() =>
        {
            using var keys = new InMemoryCredentialStore();
            var manager = new TradingSessionManager(new ProfileStore(), keys);
            var window = new AccountOverviewWindow(manager, "quik");
            try
            {
                var content = Assert.IsType<Grid>(window.Content);
                var size = new Size(window.MinWidth, window.MinHeight);
                content.Measure(size);
                content.Arrange(new Rect(size));
                content.UpdateLayout();

                var tabs = Assert.Single(content.Children.OfType<TabControl>());
                Assert.Equal(["Позиции", "Активные заявки", "Баланс"],
                    tabs.Items.Cast<TabItem>().Select(tab => (string)tab.Header));
                Assert.True(tabs.ActualHeight > 200);
            }
            finally
            {
                window.Close();
                manager.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        });
    }

    /// <summary>Checks registry identity, main-window ownership, standalone sizing and coordinated closure.</summary>
    [Fact]
    public void RegistryReusesOnlyMatchingAccountAndInstrument()
    {
        OnSta(() =>
        {
            var fixture = new Fixture();
            var owner = new Window { Width = 1, Height = 1, Opacity = 0, ShowInTaskbar = false, ShowActivated = false };
            owner.Show();
            var registry = new AccountOrdersWindowRegistry(owner, fixture.Manager);
            var first = registry.Show(fixture.Profile, fixture.Key);

            Assert.Same(first, registry.Show(fixture.Profile, fixture.Key));
            var otherPair = registry.Show(fixture.Profile, fixture.Key with { SecurityId = "ETH/USDT" });
            var otherAccount = registry.Show(fixture.Profile with { Id = Guid.NewGuid() }, fixture.Key);

            Assert.NotSame(first, otherPair);
            Assert.NotSame(first, otherAccount);
            Assert.Same(owner, first.Owner);
            var content = (FrameworkElement)first.Content;
            ((Grid)content).Background = first.Background;
            content.Measure(new Size(700, 320));
            content.Arrange(new Rect(0, 0, 700, 320));
            content.UpdateLayout();

            Assert.True(((DataGrid)first.FindName("OrdersTable")).ActualHeight > 100);

            if (Environment.GetEnvironmentVariable("BOTVIEW_ORDERS_PREVIEW") is { Length: > 0 } path)
            {
                var bitmap = new RenderTargetBitmap(700, 320, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(content);
                using var output = File.Create(path);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                encoder.Save(output);
            }

            Assert.True(first.IsVisible);
            registry.CloseAll();

            Assert.False(first.IsVisible);
            Assert.False(otherPair.IsVisible);
            Assert.False(otherAccount.IsVisible);
            owner.Close();
            fixture.DisposeAsync().AsTask().GetAwaiter().GetResult();
        });
    }

    /// <summary>Builds a stable row whose identity is independent of subsequent public feed updates.</summary>
    private static OrderBookRow Row(decimal price, OrderBookSide side) => new(price, 0, 0, side, true, false, 0);

    /// <summary>Provides a public snapshot with both sides and a visible neutral spread.</summary>
    private static OrderBookSnapshot Book() => new(new("BTC/USDT", "BTC", "USDT", .01m),
        [new(100m, 2)], [new(100.03m, 2)], DateTimeOffset.UtcNow);

    /// <summary>Waits on observable state rather than relying on worker scheduling.</summary>
    private static async Task UntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (!condition()) await Task.Delay(5, deadline.Token);
    }

    /// <summary>Finds controls in the real visual tree for layout assertions.</summary>
    private static T? FindVisual<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);

            if (child is T match)
                return match;
            if (FindVisual<T>(child) is { } nested)
                return nested;
        }

        return null;
    }

    /// <summary>Runs WPF work on an isolated STA thread and propagates assertion failures.</summary>
    private static void OnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.True(thread.Join(TimeSpan.FromSeconds(15)));

        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class ProfileStore : ITradingAccountStore, ITradingProfileNotifications
    {
        public TradingAccountsSettings Settings = new([], new Dictionary<string, Guid>());
        public event Action? Changed;

        /// <summary>Returns only fake profile metadata.</summary>
        public TradingAccountsSettings Load() => Settings;

        /// <summary>Notifies the actual session manager about profile removal.</summary>
        public void Save(TradingAccountsSettings settings)
        {
            Settings = settings;
            Changed?.Invoke();
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public TradingAccountProfile Profile { get; }
        public InstrumentKey Key { get; }
        public ProfileStore Store { get; } = new();
        public InMemoryCredentialStore Keys { get; } = new();
        public Mock<ITradingService> Adapter { get; } = new();
        public List<LimitOrderRequest> Sent { get; } = [];
        public TradingSessionManager Manager { get; }
        public OrderBookViewModel Book { get; }
        public OrderBookUpdate Update;
        public int Connections;

        /// <summary>Injects an entirely offline account, precision rules and public feed into production view models.</summary>
        public Fixture(bool futures = false)
        {
            Profile = new(Guid.NewGuid(), "Fake", "binance", TradingEnvironment.Testnet,
                futures ? TradingMarket.UsdtFutures : TradingMarket.CryptoSpot);
            Key = new("binance", futures ? "futures" : "spot", "", futures ? "BTC/USDT:USDT" : "BTC/USDT");
            Store.Settings = new([Profile], new Dictionary<string, Guid> { ["binance"] = Profile.Id });

            using (var credentials = new AccountCredentials("fake", "fake")) Keys.Write(Profile.Id, credentials);

            var account = new TradingAccountContext(Profile.Id.ToString(), "Fake", "binance", Profile.Environment, Profile.Market);
            Adapter.SetupGet(s => s.Account).Returns(account);
            Adapter.SetupGet(s => s.CanExecuteTrades).Returns(true);
            Adapter.Setup(s => s.FetchInstrumentAsync(It.IsAny<InstrumentKey>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((InstrumentKey key, CancellationToken _) => futures
                    ? new CryptoFutureInstrument
                    {
                        Key = key,
                        Symbol = key.SecurityId,
                        Name = "Fake",
                        Term = new FutureTerm.Perpetual(),
                        ContractKind = CryptoContractKind.Linear,
                        ContractSize = 1
                    }
                    : new CryptoSpotInstrument { Key = key, Symbol = key.SecurityId, Name = "Fake" });
            Adapter.Setup(s => s.FetchBalanceAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new AccountSnapshot(account, [new("USDT", 1000, 1000, 0)], [], [], DateTimeOffset.UtcNow));
            Adapter.Setup(s => s.FetchOpenOrdersAsync(It.IsAny<InstrumentKey>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<OrderSnapshot>());
            Adapter.Setup(s => s.FetchMyTradesAsync(It.IsAny<InstrumentKey>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ExecutionSnapshot>());
            Adapter.Setup(s => s.FetchPositionsAsync(It.IsAny<InstrumentKey>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<PositionSnapshot>());
            Adapter.Setup(s => s.FetchPositionModeAsync(It.IsAny<InstrumentKey>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            Adapter.Setup(s => s.AmountToPrecision(It.IsAny<InstrumentKey>(), It.IsAny<decimal>())).Returns((InstrumentKey _, decimal v) => decimal.Floor(v * 1000) / 1000);
            Adapter.Setup(s => s.PriceToPrecision(It.IsAny<InstrumentKey>(), It.IsAny<decimal>())).Returns((InstrumentKey _, decimal v) => v);
            Adapter.Setup(s => s.CreateLimitOrderAsync(It.IsAny<LimitOrderRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((LimitOrderRequest request, CancellationToken _) =>
                {
                    Sent.Add(request);

                    return Order();
                });
            Adapter.Setup(s => s.DisposeAsync()).Returns(ValueTask.CompletedTask);
            Manager = new(Store, Keys, (_, _) =>
            {
                Interlocked.Increment(ref Connections);

                return Adapter.Object;
            });
            Update = new(OrderBookInteractionTests.Book(), OrderBookConnection.Live, "Connected");
            var subscription = new Mock<IOrderBookSubscription>();
            subscription.SetupGet(s => s.Current).Returns(() => Update);
            var feed = new Mock<IOrderBookService>();
            feed.Setup(s => s.SubscribeAsync("binance", Key.SecurityId, TradingEnvironment.Testnet, It.IsAny<CancellationToken>())).ReturnsAsync(subscription.Object);
            feed.Setup(s => s.SubscribeAsync("binance", Key.SecurityId, TradingEnvironment.Testnet, TradingMarket.UsdtFutures, It.IsAny<CancellationToken>())).ReturnsAsync(subscription.Object);
            Book = new("binance", Key.SecurityId, feed.Object, Manager, TradingEnvironment.Testnet, Profile.Market);
        }

        /// <summary>Returns a stable exchange order without introducing a real trading request.</summary>
        public OrderSnapshot Order() => new(new(Key, "1"), null, OrderSide.Buy, OrderType.Limit, OrderState.Open,
            1, 0, 1, 100, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        /// <summary>Waits for authentication and public depth, then sets a valid native-unit draft.</summary>
        public async Task ReadyAsync()
        {
            await UntilAsync(() => Book.AccountStatus == "Connected" && Book.IsTradeEditable);
            await Book.StartAsync();
            Book.Refresh();
            Book.PriceText = "100";
            Book.AmountText = "1";
        }

        /// <summary>Ends only fake workers and clears fake in-memory credentials.</summary>
        public async ValueTask DisposeAsync()
        {
            await Book.DisposeAsync();
            await Manager.DisposeAsync();
            Keys.Dispose();
        }
    }
}
