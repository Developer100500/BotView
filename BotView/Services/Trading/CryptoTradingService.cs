using BotView.Models;
using static BotView.Services.Integrations.Ccxt.CcxtTradingMapper;

namespace BotView.Services.Trading;

/// <summary>Crypto spot and linear USDT futures routing, metadata and order options.</summary>
public sealed class CryptoTradingService : TradingServiceBase, IAccountOverviewSource
{
    private bool IsFutures => Account.Market == TradingMarket.UsdtFutures;

    /// <summary>Binds crypto operations to the profile's spot or futures market.</summary>
    public CryptoTradingService(TradingAccountProfile profile, ccxt.Exchange exchange)
        : base(profile, exchange, GetInstrumentMarket(profile))
    {
        if (Venue == "binance")
            Exchange.options["warnOnFetchOpenOrdersWithoutSymbol"] = false;
    }

    /// <summary>Rejects non-crypto profiles before binding the transport.</summary>
    private static string GetInstrumentMarket(TradingAccountProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return profile.Market switch
        {
            TradingMarket.CryptoSpot => "spot",
            TradingMarket.UsdtFutures => "futures",
            _ => throw new ArgumentException("A crypto spot or USDT futures profile is required.", nameof(profile))
        };
    }

    /// <summary>Returns no separate spot positions or fetches futures hedge legs and margin information.</summary>
    public override Task<IReadOnlyList<PositionSnapshot>> FetchPositionsAsync(InstrumentKey key, CancellationToken ct = default)
    {
        if (!IsFutures)
        {
            return base.FetchPositionsAsync(key, ct);
        }

        return ExecuteAsync<IReadOnlyList<PositionSnapshot>>(async () =>
        {
            ValidateInstrument(key);
            var positions = await Exchange.FetchPositions(new List<string> { key.SecurityId }, CreateParameters()).ConfigureAwait(false);

            return positions.Where(position => position.symbol == key.SecurityId)
                .Select(position => Position(position, key)).ToArray();
        }, ct);
    }

    /// <summary>Reads all open futures positions; spot holdings are shown as balances.</summary>
    Task<IReadOnlyList<PositionSnapshot>> IAccountOverviewSource.FetchAccountPositionsAsync(CancellationToken ct) =>
        ExecuteAsync<IReadOnlyList<PositionSnapshot>>(async () =>
        {
            if (!IsFutures)
                return [];

            var markets = await Exchange.LoadMarkets().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var positions = await Exchange.FetchPositions(null!, CreateOverviewParameters()).ConfigureAwait(false);

            return positions.Where(position => IsOverviewSymbol(position.symbol, markets))
                .Select(position => Position(position, OverviewKey(position.symbol!)))
                .Where(position => position.Quantity > 0).ToArray();
        }, ct);

    /// <summary>Reads all open regular orders and the separate Binance futures trigger orders.</summary>
    Task<IReadOnlyList<OrderSnapshot>> IAccountOverviewSource.FetchAccountOrdersAsync(CancellationToken ct) =>
        ExecuteAsync<IReadOnlyList<OrderSnapshot>>(async () =>
        {
            var markets = await Exchange.LoadMarkets().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var parameters = CreateOverviewParameters();
            var orders = await Exchange.FetchOpenOrders(null!, null, null, parameters).ConfigureAwait(false);
            var result = orders.Where(order => IsOverviewSymbol(order.symbol, markets))
                .Select(order => MapOrder(order, OverviewKey(order.symbol!))).ToList();

            if (IsFutures && Venue == "binance")
            {
                ct.ThrowIfCancellationRequested();
                var triggerParameters = new Dictionary<string, object>(parameters) { ["trigger"] = true };
                var stops = await Exchange.FetchOpenOrders(null!, null, null, triggerParameters).ConfigureAwait(false);

                foreach (var stop in stops.Where(order => IsOverviewSymbol(order.symbol, markets)))
                {
                    var order = MapOrder(stop, OverviewKey(stop.symbol!));
                    result.Add(order with { Reference = order.Reference with { Category = OrderCategory.Conditional } });
                }
            }

            return result.Where(order => !TradingAccountSession.Terminal(order.State))
                .DistinctBy(order => order.Reference).ToArray();
        }, ct);

    /// <summary>Enables cursor paging and settlement routing for account-wide Bybit requests.</summary>
    private Dictionary<string, object> CreateOverviewParameters()
    {
        var parameters = CreateParameters();
        if (Venue == "bybit")
        {
            parameters["paginate"] = true;
            if (IsFutures)
                parameters["settleCoin"] = "USDT";
        }

        return parameters;
    }

    /// <summary>Filters venue responses to the market configured for the profile.</summary>
    private bool IsOverviewSymbol(string? symbol, Dictionary<string, ccxt.MarketInterface> markets) =>
        symbol is not null && markets.TryGetValue(symbol, out var market) && (IsFutures
            ? market.contract == true && market.linear == true && market.settle == "USDT"
            : market.spot == true);

    /// <summary>Uses the same full market key as chart and trading routes for the returned symbol.</summary>
    private InstrumentKey OverviewKey(string symbol) => new InstrumentKey(Venue, IsFutures ? "futures" : "spot", "", symbol);

    /// <summary>Sets futures leverage once, applying it to both Bybit hedge legs; spot remains unsupported.</summary>
    public override Task SetLeverageAsync(InstrumentKey key, int leverage, CancellationToken ct = default)
    {
        if (!IsFutures)
        {
            return base.SetLeverageAsync(key, leverage, ct);
        }

        return ExecuteAsync(async () =>
        {
            ValidateInstrument(key);

            if (leverage < 1)
            {
                throw new ArgumentException("Leverage must be a whole number greater than or equal to 1.", nameof(leverage));
            }

            var parameters = new Dictionary<string, object>();

            if (Venue == "bybit")
            {
                parameters["category"] = "linear";
            }

            await Exchange.SetLeverage(leverage, key.SecurityId, parameters).ConfigureAwait(false);

            return true;
        }, ct);
    }

    /// <summary>Selects spot routing or the venue's linear USDT futures account route.</summary>
    protected override Dictionary<string, object> CreateParameters()
    {
        if (!IsFutures)
        {
            return Venue == "bybit"
                ? new Dictionary<string, object> { ["category"] = "spot" }
                : new Dictionary<string, object>();
        }

        return Venue switch
        {
            "binance" => new Dictionary<string, object> { ["type"] = "future" },
            "bybit" => new Dictionary<string, object> { ["category"] = "linear", ["type"] = "swap" },
            "okx" => new Dictionary<string, object> { ["type"] = "swap" },
            _ => throw new TradingServiceException(new TradingError("VenueUnsupported", $"Futures trading is not supported for {Venue}."))
        };
    }

    /// <summary>Reads the reported futures position mode; spot has no position mode.</summary>
    public override Task<bool?> FetchPositionModeAsync(InstrumentKey key, CancellationToken ct = default)
    {
        if (!IsFutures)
        {
            return base.FetchPositionModeAsync(key, ct);
        }

        return ExecuteAsync(async () =>
        {
            ValidateInstrument(key);

            return await ReadHedgedAsync(key).ConfigureAwait(false);
        }, ct);
    }

    /// <summary>Prefers the unified position-mode call. Venues that only expose the flag on positions, such as Bybit, use that report instead.</summary>
    private async Task<bool?> ReadHedgedAsync(InstrumentKey key)
    {
        if (Exchange.has.GetValueOrDefault("fetchPositionMode") is true)
        {
            var mode = await Exchange.FetchPositionMode(key.SecurityId, CreateParameters()).ConfigureAwait(false);

            return mode.hedged;
        }

        if (Exchange.has.GetValueOrDefault("fetchPositions") is not true)
        {
            return null;
        }

        var positions = await Exchange.FetchPositions(new List<string> { key.SecurityId }, CreateParameters()).ConfigureAwait(false);
        bool? hedged = null;

        foreach (var position in positions)
        {
            if (position.symbol is string symbol && symbol != key.SecurityId)
            {
                continue;
            }

            if (position.hedged is not bool value)
            {
                continue;
            }

            if (hedged is bool known && known != value)
            {
                return null;
            }

            hedged = value;
        }

        return hedged;
    }

    /// <summary>Maps one-way and hedge orders to the venue's explicit parameters. The account mode is never guessed.</summary>
    private Dictionary<string, object> OrderParameters(bool reduceOnly, PositionSide? side, bool? hedged)
    {
        // The exchange did not report one-way or hedge mode, so the order is refused rather than guessed.
        if (hedged is not bool twoWay)
        {
            throw new TradingServiceException(new TradingError("PositionModeUnavailable",
                "The exchange did not report whether this account is in one-way or hedge mode."));
        }

        var parameters = CreateParameters();

        // Reduce-only tells the venue this order may only shrink an existing position.
        if (reduceOnly)
        {
            parameters["reduceOnly"] = true;
        }

        // One-way mode has a single net position, addressed by Buy or Sell alone.
        if (!twoWay)
        {
            // A Long or Short side belongs to hedge mode and is not accepted here.
            if (side is not null)
            {
                throw new TradingServiceException(new TradingError("PositionSideNotUsed", "One-way mode uses Buy or Sell only."));
            }

            switch (Venue)
            {
                case "binance":
                    parameters["positionSide"] = "BOTH";
                    break;
                case "bybit":
                    parameters["positionIdx"] = 0;
                    break;
                case "okx":
                    parameters["posSide"] = "net";
                    break;
                default: throw UnsupportedVenue();
            }

            return parameters;
        }

        // Hedge mode keeps long and short open together, so the order must name one of those legs.
        if (side is not (PositionSide.Long or PositionSide.Short))
        {
            throw new TradingServiceException(new TradingError("PositionSideRequired", "Select Long or Short for a hedge-mode futures order."));
        }

        switch (Venue)
        {
            case "binance":
                parameters["positionSide"] = side == PositionSide.Long ? "LONG" : "SHORT";
                break;
            case "bybit":
                parameters["positionIdx"] = side == PositionSide.Long ? 1 : 2;
                break;
            case "okx":
                parameters["posSide"] = side == PositionSide.Long ? "long" : "short";
                break;
            default:
                throw UnsupportedVenue();
        }

        return parameters;
    }

    /// <summary>Keeps an unknown venue from receiving another exchange's position fields.</summary>
    private TradingServiceException UnsupportedVenue() =>
        new TradingServiceException(new TradingError("VenueUnsupported", $"Futures position mode is not supported for {Venue}."));

    /// <summary>Preserves spot maker-only intent or applies futures position and duration parameters.</summary>
    protected override Dictionary<string, object> CreateLimitOrderParameters(LimitOrderRequest request, bool? hedged)
    {
        if (IsFutures)
        {
            var futuresParameters = OrderParameters(request.ReduceOnly, request.PositionSide, hedged);

            if (request.PostOnly)
                futuresParameters["timeInForce"] = Venue == "binance" ? "GTX" : "PostOnly";
            else
                futuresParameters["timeInForce"] = "GTC";

            return futuresParameters;
        }

        if (hedged is not null)
        {
            throw new NotSupportedException("Spot orders do not use a position mode.");
        }

        var parameters = CreateParameters();

        if (request.PostOnly)
        {
            parameters["postOnly"] = true;
        }
        else
        {
            parameters["timeInForce"] = "GTC";
        }

        return parameters;
    }

    /// <summary>Uses ordinary spot routing or adds the reported futures position mode and Reduce-only flag.</summary>
    protected override Dictionary<string, object> CreateMarketOrderParameters(MarketOrderRequest request, bool? hedged) =>
        IsFutures
            ? OrderParameters(request.ReduceOnly, request.PositionSide, hedged)
            : base.CreateMarketOrderParameters(request, hedged);

    /// <summary>Loads the public list of linear USDT contracts matching a spot pair without requiring keys.</summary>
    public Task<IReadOnlyList<string>> FetchTradingPairsAsync(string spotSymbol, CancellationToken ct = default) =>
        ExecuteAsync<IReadOnlyList<string>>(async () =>
        {
            if (!IsFutures)
            {
                throw new NotSupportedException("The contract catalog requires a USDT futures profile.");
            }

            var markets = await Exchange.LoadMarkets().ConfigureAwait(false);
            var pair = spotSymbol.Split(':')[0];

            return markets.Values.Where(m => m.contract == true && m.linear == true && m.settle == "USDT"
                    && m.active != false && m.symbol!.Split(':')[0] == pair)
                .OrderBy(m => m.expiry.HasValue).ThenBy(m => m.expiry).Select(m => m.symbol!).ToArray();
        }, ct);
}
