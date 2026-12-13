using BotView.Models;

namespace BotView.Services.Trading;

/// <summary>Order-book adapter contract. Calls return exchange data or throw; no recovery or local trade policy.</summary>
public interface ITradingService : IAsyncDisposable
{
    TradingAccountContext Account { get; }

    /// <summary>Read-only adapters explicitly disable mutations while retaining account display support.</summary>
    bool CanExecuteTrades => true;

    /// <summary>Returns the operations supported by this account and instrument.</summary>
    TradingCapabilities GetCapabilities(InstrumentKey instrument) =>
        TradingCapabilityDefaults.Crypto(Account.Market);

    /// <summary>Submits request as an actual conditional transaction under token ct.</summary>
    Task<OrderSnapshot> CreateConditionalOrderAsync(ConditionalOrderRequest request, CancellationToken ct = default) =>
        throw new NotSupportedException("Нет отдельного маршрута условной заявки.");

    /// <summary>Loads native units and precision metadata for the selected listing.</summary>
    Task<TradingInstrument> FetchInstrumentAsync(InstrumentKey instrument, CancellationToken ct = default);

    /// <summary>Formats native order quantity with the provider's precision rules.</summary>
    decimal AmountToPrecision(InstrumentKey instrument, decimal quantity);

    /// <summary>Formats a limit price with the provider's precision rules.</summary>
    decimal PriceToPrecision(InstrumentKey instrument, decimal price);

    /// <summary>Sends one limit order, returning the provider's acknowledgement.</summary>
    Task<OrderSnapshot> CreateLimitOrderAsync(LimitOrderRequest request, CancellationToken ct = default);

    /// <summary>Sends one market order without a price or maker flag.</summary>
    Task<OrderSnapshot> CreateMarketOrderAsync(MarketOrderRequest request, CancellationToken ct = default);

    /// <summary>Requests cancellation once; a returned acknowledgement is not a promise of no fills.</summary>
    Task<OrderSnapshot> CancelOrderAsync(OrderReference order, CancellationToken ct = default);

    /// <summary>Reads the last traded price of instrument with cancellation token ct.</summary>
    Task<decimal> FetchLastAsync(InstrumentKey instrument, CancellationToken ct = default) =>
        throw new NotSupportedException("Нет источника цены срабатывания.");

    /// <summary>Fetches a specific exchange order.</summary>
    Task<OrderSnapshot> FetchOrderAsync(OrderReference order, CancellationToken ct = default);

    /// <summary>Fetches the selected instrument's current open orders.</summary>
    Task<IReadOnlyList<OrderSnapshot>> FetchOpenOrdersAsync(InstrumentKey instrument, CancellationToken ct = default);

    /// <summary>Fetches recent executions for display.</summary>
    Task<IReadOnlyList<ExecutionSnapshot>> FetchMyTradesAsync(InstrumentKey instrument, CancellationToken ct = default);

    /// <summary>Fetches balances and available collateral reported by the provider.</summary>
    Task<AccountSnapshot> FetchBalanceAsync(CancellationToken ct = default);

    /// <summary>Fetches contract positions; spot returns an empty list.</summary>
    Task<IReadOnlyList<PositionSnapshot>> FetchPositionsAsync(InstrumentKey instrument, CancellationToken ct = default);

    /// <summary>Reads the exchange position mode once when the session first connects, using the initial instrument.
    /// True is hedge (two-way), false is one-way, and null means the exchange did not report it.</summary>
    Task<bool?> FetchPositionModeAsync(InstrumentKey instrument, CancellationToken ct = default);

    /// <summary>Sets leverage for a futures instrument once; spot trading does not support leverage.</summary>
    Task SetLeverageAsync(InstrumentKey instrument, int leverage, CancellationToken ct = default);

    /// <summary>Reports whether this connection supports a private update source.</summary>
    bool SupportsStream(TradingStream stream);

    /// <summary>Reads one detached order batch from a private stream.</summary>
    Task<IReadOnlyList<OrderSnapshot>> WatchOrdersAsync(InstrumentKey instrument, CancellationToken ct = default);

    /// <summary>Reads one detached execution batch from a private stream.</summary>
    Task<IReadOnlyList<ExecutionSnapshot>> WatchMyTradesAsync(InstrumentKey instrument, CancellationToken ct = default);

    /// <summary>Reads one detached account balance update.</summary>
    Task<AccountSnapshot> WatchBalanceAsync(CancellationToken ct = default);
}


internal static class TradingCapabilityDefaults
{
    /// <summary>Returns the established feature set of the crypto adapter for market.</summary>
    internal static TradingCapabilities Crypto(TradingMarket market) =>
        TradingCapabilities.Limit | TradingCapabilities.Market | TradingCapabilities.PostOnly |
        TradingCapabilities.MonetaryQuantity | TradingCapabilities.CancelOrders |
        (market == TradingMarket.UsdtFutures
            ? TradingCapabilities.ConditionalOrders | TradingCapabilities.StopLoss | TradingCapabilities.TakeProfit |
              TradingCapabilities.TrailingStop | TradingCapabilities.TrailingTakeProfit | TradingCapabilities.ShortSelling |
              TradingCapabilities.ClosePosition | TradingCapabilities.HoldPosition | TradingCapabilities.NativeReduceOnly |
              TradingCapabilities.HedgeMode | TradingCapabilities.SetLeverage | TradingCapabilities.ServerProtection |
              TradingCapabilities.LocalProtection : TradingCapabilities.None);
}
