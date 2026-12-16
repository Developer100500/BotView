using System.IO;
using System.Runtime.CompilerServices;
using BotView.Chart;
using BotView.Configuration;
using BotView.Database;
using BotView.Models;
using BotView.Services;
using BotView.Services.Integrations.Quik;
using BotView.ViewModels;
using Moq;

namespace BotView.Tests;

public sealed class InstrumentCatalogViewModelTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TradingInstrument[] Instruments =
    [
        new StockInstrument
        {
            Key = new InstrumentKey("MOEX", "shares", "TQBR", "SBER"),
            Symbol = "TQBR:SBER",
            Name = "Sberbank",
            LotSize = 10,
            PriceStep = .01m
        },
        new BondInstrument
        {
            Key = new InstrumentKey("MOEX", "bonds", "TQOB", "SU26238RMFS4"),
            Symbol = "TQOB:SU26238RMFS4",
            Name = "OFZ 26238"
        },
        new TraditionalFutureInstrument
        {
            Key = new InstrumentKey("MOEX", "futures", "SPBFUT", "SiZ6"),
            Symbol = "SPBFUT:SiZ6",
            Name = "Dollar December",
            Term = new FutureTerm.Dated(new DateOnly(2026, 12, 17))
        }
    ];

    [Fact]
    public async Task CatalogOnlyStartupSearchAndCategoriesNeverRequestCandlesOrDemoData()
    {
        var provider = new CatalogProvider();
        await using var exchange = new ExchangeService([provider], maxRetryAttempts: 1);
        await using var marketData = new MarketDataService(exchange);
        using var vm = Create(exchange, marketData);
        var errors = new List<string>();
        vm.ErrorOccurred += (_, message) => errors.Add(message);

        await vm.StartAsync();

        Assert.True(vm.IsInstrumentCatalogMode);
        Assert.False(vm.IsChartMode);
        Assert.False(vm.IsBusy);
        Assert.Empty(vm.Timeframes);
        Assert.Null(vm.CurrentSeries);
        Assert.Empty(errors);
        Assert.Equal(["Shares", "Bonds", "Futures"], vm.CatalogCategories);
        Assert.Equal("Shares", vm.SelectedCatalogCategory);
        Assert.Equal("SBER", Assert.Single(vm.CatalogRows).Ticker);
        vm.SelectedCatalogCategory = "Bonds";

        Assert.Equal("SU26238RMFS4", Assert.Single(vm.CatalogRows).Ticker);
        vm.SelectedCatalogCategory = "Shares";
        vm.SearchText = "sBeR";

        Assert.Equal("SBER", Assert.Single(vm.CatalogRows).Ticker);
        vm.SearchText = "siz6";
        Assert.Empty(vm.CatalogRows);

        vm.SelectedCatalogCategory = "Futures";

        Assert.Equal("Futures", Assert.Single(vm.CatalogRows).Type);
        vm.SearchText = "does not exist";

        Assert.Empty(vm.CatalogRows);
        Assert.Equal("Found: 0 of 3", vm.CatalogCountText);
        vm.IsSearchDropdownOpen = true;

        Assert.False(vm.IsSearchDropdownOpen);
        Assert.Equal(1, provider.Requests);
        await vm.LoadOlderAsync();

        Assert.Null(vm.CurrentSeries);
    }

    /// <summary>Orders each filtered catalog by daily turnover, with missing values last.</summary>
    [Fact]
    public async Task CatalogDefaultsToDescendingDailyTurnover()
    {
        TradingInstrument[] instruments =
        [
            Instruments[0] with { Name = "Unknown", DailyTurnover = null },
            Instruments[0] with { Name = "Low", DailyTurnover = 10m },
            Instruments[0] with { Name = "High", DailyTurnover = 100m },
            Instruments[0] with { Name = "Zero", DailyTurnover = 0m }
        ];
        var provider = new CatalogProvider { Load = _ => Task.FromResult<IReadOnlyList<TradingInstrument>>(instruments) };
        await using var exchange = new ExchangeService([provider], maxRetryAttempts: 1);
        await using var data = new MarketDataService(exchange);
        using var vm = Create(exchange, data);

        await vm.StartAsync();

        Assert.Equal(["High", "Low", "Zero", "Unknown"], vm.CatalogRows.Select(row => row.Name));

        vm.SearchText = "o";

        Assert.Equal(["Low", "Zero", "Unknown"], vm.CatalogRows.Select(row => row.Name));
    }

    [Fact]
    public async Task FailedRefreshPreservesThePreviousSnapshotAndReportsAnInlineError()
    {
        var provider = new CatalogProvider();
        await using var exchange = new ExchangeService([provider], maxRetryAttempts: 1);
        await using var data = new MarketDataService(exchange);
        using var vm = Create(exchange, data);
        var modalErrors = 0;
        vm.ErrorOccurred += (_, _) => modalErrors++;
        await vm.StartAsync();
        var original = vm.CatalogRows;
        provider.Load = _ => throw new TimeoutException("QUIK unavailable");

        await vm.RefreshCatalogAsync();

        Assert.Same(original, vm.CatalogRows);
        Assert.Contains("List was not refreshed", vm.CatalogErrorText);
        Assert.Contains("QUIK unavailable", vm.CatalogErrorText);
        Assert.Equal(0, modalErrors);
        Assert.False(vm.IsCatalogLoading);
        provider.Load = _ => Task.FromResult<IReadOnlyList<TradingInstrument>>([]);
        await vm.RefreshCatalogAsync();

        Assert.Empty(vm.CatalogRows);
        Assert.Empty(vm.CatalogErrorText);
    }

    [Fact]
    public async Task FailedInitialLoadIsInlineAndCanBeRetried()
    {
        var provider = new CatalogProvider { Load = _ => throw new InvalidOperationException("Start Lua") };
        await using var exchange = new ExchangeService([provider], maxRetryAttempts: 1);
        await using var data = new MarketDataService(exchange);
        using var vm = Create(exchange, data);
        var errors = 0;
        vm.ErrorOccurred += (_, _) => errors++;
        await vm.StartAsync();

        Assert.Empty(vm.CatalogRows);
        Assert.Contains("Start Lua", vm.CatalogErrorText);
        Assert.False(vm.IsBlockingBusy);
        Assert.True(vm.RefreshCatalogCommand.CanExecute(null));
        Assert.Equal(0, errors);
        provider.Load = _ => Task.FromResult<IReadOnlyList<TradingInstrument>>(Instruments);
        await vm.RefreshCatalogAsync();

        Assert.Equal("SBER", Assert.Single(vm.CatalogRows).Ticker);
        Assert.Empty(vm.CatalogErrorText);
    }

    [Fact]
    public async Task SwitchingBackToCryptoCancelsTheCatalogAndIgnoresItsLateResult()
    {
        var crypto = new CandleProvider();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<IReadOnlyList<TradingInstrument>>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken catalogToken = default;
        var catalog = new CatalogProvider
        {
            Load = token =>
            {
                catalogToken = token;
                requested.TrySetResult();

                return finish.Task;
            }
        };
        await using var exchange = new ExchangeService([crypto, catalog], maxRetryAttempts: 1);
        await using var data = new MarketDataService(exchange);
        using var vm = Create(exchange, data);
        var failures = new List<string>();
        vm.ErrorOccurred += (_, message) => failures.Add(message);
        await vm.StartAsync();

        Assert.NotNull(vm.CurrentSeries);
        var initialRequests = crypto.CandleRequests;

        vm.SelectedExchange = "quik";
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(3), Ct);

        Assert.True(vm.IsCatalogLoading);
        Assert.False(vm.IsBlockingBusy);
        Assert.Null(vm.CurrentSeries);
        Assert.Empty(vm.Timeframes);
        Assert.Equal(initialRequests, crypto.CandleRequests);

        vm.SelectedExchange = "binance";

        Assert.True(catalogToken.IsCancellationRequested);
        await Until(() => vm.CurrentSeries is not null && !vm.IsBusy);
        finish.SetResult(Instruments);
        await Task.Yield();

        Assert.Equal("binance", vm.SelectedExchange);
        Assert.False(vm.IsInstrumentCatalogMode);
        Assert.Equal(new[] { "1m" }, vm.Timeframes);
        Assert.Empty(vm.CatalogRows);
        Assert.Empty(vm.CatalogErrorText);
        Assert.NotNull(vm.CurrentSeries);
        Assert.Empty(failures);
    }

    [Fact]
    public async Task EnteringCatalogCancelsAnUnfinishedCandleLoad()
    {
        var crypto = new CandleProvider { BlockHistory = true };
        var catalog = new CatalogProvider();
        await using var exchange = new ExchangeService([crypto, catalog], maxRetryAttempts: 1);
        await using var data = new MarketDataService(exchange);
        using var vm = Create(exchange, data);
        var pending = vm.StartAsync();
        await crypto.HistoryStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), Ct);
        vm.SelectedExchange = "quik";
        await Until(() => vm.CatalogRows.Count == 1 && !vm.IsCatalogLoading);
        await pending;

        Assert.True(crypto.HistoryToken.IsCancellationRequested);
        Assert.Null(vm.CurrentSeries);
        Assert.Empty(vm.CatalogErrorText);
    }

    /// <summary>Verifies candle loading and recovery for the specified MOEX board and security.</summary>
    [Theory]
    [InlineData("TQBR", "SBER")]
    [InlineData("TQOB", "SU26238RMFS4")]
    [InlineData("TQCB", "RU000A10B7T1")]
    [InlineData("SPBFUT", "SiZ6")]
    public async Task QuikChartRetriesTheSameTerminalListingAfterAnInlineError(string board, string security)
    {
        const string connection = "quik:127.0.0.1:34230";
        const string bridgeError = "Для свечей запустите BotViewQuik.lua из комплекта BotView.";
        var options = new QuikConnectionOptions { Port = 34230 };
        var listing = MoexMarkets.Key(board, security);
        var instrument = QuikInstrumentProvider.MapInstrument(listing, new QuikSecurityDescription(security, null, 1, .01));
        await using var exchange = new ExchangeService([new CatalogProvider()], maxRetryAttempts: 1);

        var data = new Mock<IMarketDataService>();
        var subscription = new Mock<IMarketDataSubscription>();
        var series = new CandleSeries();
        series.LoadInitial([new Candle { Timestamp = 60_000, Open = 1, High = 2, Low = 1, Close = 2, Volume = 1 }]);
        subscription.SetupGet(s => s.Series).Returns(series);

        using var vm = Create(exchange, data.Object);
        var errors = new List<string>();
        vm.ErrorOccurred += (_, message) => errors.Add(message);
        await vm.StartAsync();

        var key = new CandleCacheKey("quik", instrument.Symbol, vm.SelectedTimeframe, TradingEnvironment.Production,
            MoexMarkets.Boards[board], listing, connection);
        data.SetupSequence(s => s.SubscribeAsync(key, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NotSupportedException(bridgeError))
            .ReturnsAsync(subscription.Object);

        vm.SelectQuikListing(instrument, options);
        await Until(() => vm.QuikChartStatus == bridgeError && !vm.IsBusy);

        Assert.True(vm.HasQuikChart);
        Assert.Equal((instrument, options), vm.QuikChart);
        Assert.False(vm.IsInstrumentCatalogMode);
        Assert.Null(vm.CurrentSeries);
        Assert.Empty(errors);

        await vm.ReloadQuikChartAsync();

        Assert.Equal(key, vm.ChartKey);
        Assert.Same(series, vm.CurrentSeries);
        Assert.Empty(vm.QuikChartStatus);

        vm.ShowQuikCatalog();
        await Until(() => !vm.IsCatalogLoading);
        Assert.True(vm.IsInstrumentCatalogMode);
        Assert.Null(vm.QuikChart);
        Assert.Null(vm.CurrentSeries);
        subscription.Verify(s => s.Dispose(), Times.Once);
    }

    /// <summary>Restores MOEX favorites and resolves their saved codes to exact catalog listings from every category.</summary>
    [Fact]
    public async Task QuikFavoritesResolveStocksAndFuturesFromTheFullCatalog()
    {
        var path = Path.Combine(Path.GetTempPath(), $"BotView-favorites-{Guid.NewGuid():N}.json");
        var store = new FavoritePairsStore(path);
        var stock = Instruments[0];
        var future = Instruments[2];
        var options = new QuikConnectionOptions { Port = 34230 };

        try
        {
            store.Add("quik", stock.Symbol);
            store.Add("quik", future.Symbol);
            Assert.Contains("SPBFUT:SIZ6", store.GetFavorites("quik"));

            var provider = new CatalogProvider();
            await using var exchange = new ExchangeService([provider], maxRetryAttempts: 1);
            var data = new Mock<IMarketDataService>();
            var subscription = new Mock<IMarketDataSubscription>();
            subscription.SetupGet(s => s.Series).Returns(new CandleSeries());
            data.Setup(s => s.SubscribeAsync(It.IsAny<CandleCacheKey>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(subscription.Object);

            using var vm = new MainWindowViewModel(new DatabaseService(), new DataProvider(exchange), exchange,
                data.Object, new MetricsController(exchange), store);
            await vm.StartAsync();
            vm.SelectQuikListing(stock, options);

            Assert.Equal([stock.Symbol, future.Symbol], vm.favTradingPairs.Select(pair => pair.Symbol));
            Assert.Same(future, vm.FindQuikListing("SPBFUT:SIZ6"));
            Assert.Null(vm.FindQuikListing("TQBR:SIZ6"));
            Assert.Equal(stock.Key, vm.ChartKey.Listing);

            vm.SelectQuikListing(future, options);

            Assert.Same(stock, vm.FindQuikListing("TQBR:SBER"));
            Assert.Equal(future.Key, vm.ChartKey.Listing);
            Assert.Equal(options.ConnectionId, vm.ChartKey.Connection);
            Assert.True(vm.IsCurrentPairFavorite);
            Assert.Equal(1, provider.Requests);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static MainWindowViewModel Create(IExchangeService exchange, IMarketDataService data) =>
        new(new DatabaseService(), new DataProvider(exchange), exchange, data, new MetricsController(exchange));

    private static async Task Until(Func<bool> done)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));

        while (!done()) await Task.Delay(10, timeout.Token);
    }

    private sealed class CatalogProvider : IInstrumentProvider
    {
        public ExchangeDefinition Definition { get; } = new("quik", "QUIK / MOEX", "", true, [], "quiksharp", "MOEX");
        public Func<CancellationToken, Task<IReadOnlyList<TradingInstrument>>> Load { get; set; } =
            _ => Task.FromResult<IReadOnlyList<TradingInstrument>>(Instruments);
        public int Requests { get; private set; }

        public Task<IReadOnlyList<TradingInstrument>> GetInstrumentsAsync(CancellationToken ct = default)
        {
            Requests++;

            return Load(ct);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CandleProvider : IMarketDataProvider
    {
        public ExchangeDefinition Definition { get; } = new("binance", "Crypto", "", true, ["1m"]);
        public int CandleRequests { get; private set; }
        public bool BlockHistory { get; init; }
        public TaskCompletionSource HistoryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken HistoryToken { get; private set; }

        public Task<IReadOnlyList<TradingInstrument>> GetInstrumentsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TradingInstrument>>(
            [
                new CryptoSpotInstrument
                {
                    Key = new InstrumentKey("binance", "spot", "", "BTC/USDT"),
                    Symbol = "BTC/USDT",
                    Name = "Bitcoin"
                }
            ]);

        public async Task<Candle[]> GetCandlesAsync(InstrumentKey instrument, string timeframe, DateTimeOffset? beforeExclusive,
            int limit, CancellationToken ct = default)
        {
            CandleRequests++;
            HistoryToken = ct;
            HistoryStarted.TrySetResult();

            if (BlockHistory)
                await Task.Delay(Timeout.Infinite, ct);

            return [new() { Timestamp = 60_000, Open = 1, High = 2, Low = 1, Close = 2, Volume = 1 }];
        }

        public async IAsyncEnumerable<CandleUpdate> WatchCandlesAsync(InstrumentKey instrument, string timeframe,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);

            yield break;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
