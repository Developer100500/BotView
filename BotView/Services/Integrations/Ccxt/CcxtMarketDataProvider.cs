using System.Runtime.CompilerServices;
using BotView.Configuration;
using BotView.Services;
using BotView.Models;

namespace BotView.Services.Integrations.Ccxt;

/// <summary>All CCXT candle transport, native paging and symbol mapping stays in this adapter.</summary>
public sealed class CcxtMarketDataProvider : IMarketDataProvider, IMarketMoversProvider
{
    private readonly bool _futures;
    private readonly Lazy<ccxt.Exchange> _client;
    private readonly TimeSpan _pollInterval;
    private readonly SemaphoreSlim _instrumentGate = new(1, 1);
    private TradingInstrument[]? _instruments;

    public ExchangeDefinition Definition { get; }

    public static IEnumerable<IMarketDataProvider> CreateDefaults(TimeSpan? pollInterval = null) =>
        MarketCatalog.Exchanges.Where(d => d.ProviderId == "ccxt")
            .Select(d => (IMarketDataProvider)new CcxtMarketDataProvider(d, pollInterval));

    public CcxtMarketDataProvider(ExchangeDefinition definition, TimeSpan? pollInterval = null,
        TradingEnvironment environment = TradingEnvironment.Production, TradingMarket market = TradingMarket.CryptoSpot)
    {
        Definition = definition;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(1);

        if (_pollInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(pollInterval));

        _futures = market == TradingMarket.UsdtFutures;

        if (market is not (TradingMarket.UsdtFutures or TradingMarket.CryptoSpot) ||
            !Enum.IsDefined(environment) || ((_futures || environment != TradingEnvironment.Production)
                && definition.Id is not ("binance" or "bybit")))
            throw new NotSupportedException("Unsupported candle route.");

        _client = new Lazy<ccxt.Exchange>(() =>
        {
            var settings = ProOrderBookClient.CreateSettings();

            if (_futures)
            {
                var options = (Dictionary<string, object>)settings["options"];
                options["defaultType"] = definition.Id == "binance" ? "future" : "swap";
                options["defaultSubType"] = "linear";
                options["fetchMarkets"] = new Dictionary<string, object> { ["types"] = new List<object> { "linear" } };
            }

            var client = definition.Id switch
            {
                "binance" when _futures => new ccxt.binanceusdm(settings),
                "binance" => new ccxt.binance(settings),
                "bybit" => new ccxt.bybit(settings),
                _ => CreateClient(definition.Id)
            };

            if (environment == TradingEnvironment.Testnet)
                client.setSandboxMode(true);

            return client;
        });
    }

    internal static ccxt.Exchange CreateClient(string id) => id.ToLowerInvariant() switch
    {
        "binance" => new ccxt.binance(),
        "bybit" => new ccxt.bybit(),
        "okx" => new ccxt.okx(),
        "kraken" => new ccxt.kraken(),
        _ => throw new NotSupportedException($"No CCXT adapter is registered for '{id}'.")
    };

    /// <summary>Loads the active market catalog, preserving native quantity, price precision and limits.</summary>
    public async Task<IReadOnlyList<TradingInstrument>> GetInstrumentsAsync(CancellationToken ct = default)
    {
        await _instrumentGate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            if (_instruments is not null)
                return _instruments;

            var markets = await _client.Value.LoadMarkets().WaitAsync(ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            _instruments = markets.Values.Where(m => m.active != false &&
                    (_futures ? m.contract == true && m.linear == true && m.settle == "USDT" &&
                        (m.swap == true || m.future == true) && m.quote == "USDT" : m.spot == true) &&
                    !string.IsNullOrWhiteSpace(m.symbol))
                .Select(m => MapInstrument(m, Definition.Id, Convert.ToInt32(_client.Value.precisionMode)))
                .Where(i => !_futures || i is CryptoFutureInstrument
                    { ContractSize: > 0, PriceStep: > 0, Limits.QuantityStep: > 0 })
                .DistinctBy(m => m.Symbol, StringComparer.OrdinalIgnoreCase)
                .OrderBy(m => m.Symbol, StringComparer.OrdinalIgnoreCase).ToArray();

            return _instruments;
        }
        finally { _instrumentGate.Release(); }
    }

    /// <summary>Maps the native spot or contract listing, units, settlement and known precision/limits.</summary>
    internal static TradingInstrument MapInstrument(ccxt.MarketInterface market, string venue, int precisionMode)
    {
        var isContract = market.contract == true;

        if (!isContract && market.spot != true)
        {
            throw new NotSupportedException("The CCXT market does not describe a spot or contract listing.");
        }

        var symbol = market.symbol!;
        var key = new InstrumentKey(venue, isContract ? "futures" : "spot", "", symbol);
        var priceStep = PrecisionStep(market.precision?.price, precisionMode);
        var limits = new OrderLimits
        {
            QuantityStep = PrecisionStep(market.precision?.amount, precisionMode),
            MinQuantity = DecimalValue(market.limits?.amount?.min),
            MaxQuantity = DecimalValue(market.limits?.amount?.max),
            MinPrice = DecimalValue(market.limits?.price?.min),
            MaxPrice = DecimalValue(market.limits?.price?.max),
            MinNotional = DecimalValue(market.limits?.cost?.min),
            MaxNotional = DecimalValue(market.limits?.cost?.max)
        };

        if (!isContract)
        {
            return new CryptoSpotInstrument
            {
                Key = key,
                Symbol = symbol,
                Name = symbol,
                BaseAsset = market.baseCurrency,
                Currency = market.quote,
                SettlementCurrency = market.quote,
                PriceStep = priceStep,
                Limits = limits
            };
        }

        return new CryptoFutureInstrument
        {
            Key = key,
            Symbol = symbol,
            Name = symbol,
            BaseAsset = market.baseCurrency,
            Currency = market.quote,
            SettlementCurrency = market.settle,
            PriceStep = priceStep,
            Limits = limits,
            Term = MapFutureTerm(market),
            ContractSize = DecimalValue(market.contractSize),
            ContractKind = (market.linear, market.inverse) switch
            {
                (true, not true) => CryptoContractKind.Linear,
                (not true, true) => CryptoContractKind.Inverse,
                _ => CryptoContractKind.Unknown
            }
        };
    }

    /// <summary>Reads contract term flags and converts a valid CCXT expiry timestamp to its UTC date.</summary>
    private static FutureTerm MapFutureTerm(ccxt.MarketInterface market)
    {
        if (market.swap == true || market.type == "swap")
        {
            return new FutureTerm.Perpetual();
        }

        DateOnly? date = null;
        if (market.expiry is { } expiry && expiry > 0 && expiry <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
        {
            date = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(expiry).UtcDateTime);
        }

        return market.future == true || market.type == "future" || date.HasValue
            ? new FutureTerm.Dated(date)
            : new FutureTerm.Unknown();
    }

    /// <summary>Converts fixed tick/decimal-place precision; significant digits have no fixed step.</summary>
    private static decimal? PrecisionStep(double? precision, int mode)
    {
        if (!precision.HasValue || !double.IsFinite(precision.Value))
            return null;
        if (mode == 4)
            return DecimalValue(precision) is > 0 and var step ? step : null;
        if (mode != 2 || precision.Value != Math.Truncate(precision.Value) || precision.Value is < -28 or > 28)
            return null;

        var result = 1m;

        for (var i = 0; i < Math.Abs(precision.Value); i++) result = precision.Value > 0 ? result / 10 : result * 10;

        return result;
    }

    /// <summary>Leaves absent, nonfinite and out-of-range metadata unknown.</summary>
    private static decimal? DecimalValue(double? value)
    {
        if (!value.HasValue || !double.IsFinite(value.Value))
            return null;

        try { return (decimal)value.Value; }
        catch (OverflowException) { return null; }
    }

    public async Task<Candle[]> GetCandlesAsync(InstrumentKey instrument, string timeframe,
        DateTimeOffset? beforeExclusive, int limit, CancellationToken ct = default)
    {
        if (limit <= 0)
            throw new ArgumentOutOfRangeException(nameof(limit));
        if (!Definition.SupportsTimeframe(timeframe))
            throw new NotSupportedException($"Unsupported timeframe '{timeframe}'.");
        if (instrument.Venue != Definition.Id || instrument.Market != (_futures ? "futures" : "spot") || instrument.Board != "")
            throw new NotSupportedException("Instrument does not match the candle connection.");

        var result = new SortedDictionary<long, Candle>();
        var before = beforeExclusive?.ToUnixTimeMilliseconds();
        var pageLimit = Definition.Id switch { "okx" => 100, "kraken" => 720, _ => 1000 };

        while (result.Count < limit)
        {
            ct.ThrowIfCancellationRequested();
            var requested = Definition.Id == "kraken" ? pageLimit : Math.Min(pageLimit, limit - result.Count);
            var parameters = new Dictionary<string, object>();

            // CCXT 4.5.84 maps until to Binance endTime, Bybit end and OKX after.
            if (before.HasValue && Definition.Id != "kraken")
            {
                parameters["until"] = Definition.Id == "okx" ? before.Value : before.Value - 1;

                if (Definition.Id == "okx")
                    parameters["type"] = "HistoryCandles";
            }

            var rows = await _client.Value.FetchOHLCV(instrument.SecurityId, timeframe, null, requested, parameters)
                .WaitAsync(ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            if (rows.Count == 0)
                break;

            var candles = CcxtCandleConverter.ConvertFromCCXT(rows, timeframe);
            var earlier = candles.Where(c => !before.HasValue || c.Timestamp < before.Value).ToArray();

            if (earlier.Length == 0)
                break;

            foreach (var candle in earlier) result[candle.Timestamp] = candle;

            var nextBefore = earlier.Min(c => c.Timestamp);

            if (before.HasValue && nextBefore >= before.Value)
                break;

            before = nextBefore;

            // Kraken exposes only its recent OHLC window; another request cannot extend it.
            if (Definition.Id == "kraken")
                break;
        }

        return result.Values.TakeLast(limit).ToArray();
    }

    public async IAsyncEnumerable<CandleUpdate> WatchCandlesAsync(InstrumentKey instrument, string timeframe,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            var candles = await GetCandlesAsync(instrument, timeframe, null, 3, ct).ConfigureAwait(false);

            for (var i = 0; i < candles.Length; i++)
                yield return new CandleUpdate(candles[i], IsClosed: i < candles.Length - 1 ||
                    candles[i].OpenTimeUtc + MarketCatalog.GetTimeframe(timeframe).Duration <= DateTimeOffset.UtcNow);

            await Task.Delay(_pollInterval, ct).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<MarketMover>> GetMarketMoversAsync(CancellationToken ct = default)
    {
        var client = _client.Value;
        var markets = await client.LoadMarkets().WaitAsync(ct).ConfigureAwait(false);
        var tickers = await client.FetchTickers(null!, new Dictionary<string, object> { ["type"] = "spot" })
            .WaitAsync(ct).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();

        return MarketMoversCalculator.Calculate(markets.Values, tickers.tickers);
    }

    public async ValueTask DisposeAsync()
    {
        if (_client.IsValueCreated)
            await _client.Value.Close().ConfigureAwait(false);
    }
}
