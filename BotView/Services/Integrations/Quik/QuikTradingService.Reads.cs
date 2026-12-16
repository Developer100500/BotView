using System.Collections.Concurrent;
using System.Globalization;
using QuikSharp.DataStructures;
using NativeOrder = QuikSharp.DataStructures.Transaction.Order;
using NativeTrade = QuikSharp.DataStructures.Transaction.Trade;
using AccountBalance = BotView.Models.AccountBalance;

namespace BotView.Services.Integrations.Quik;

public sealed record QuikAccountDetails(
    string Firm,    // broker
    string Client,  // client ID
    string Account, // trading account
    int LimitKind,  // clearing date, like T0, T1 or T2
    string Classes  // Security type. For example, TQBR for stocks and SPBFUT for futures
)
{
    public string Label => $"{Firm} · {Account} · client {Client} · limit {LimitKind}";
}

/// <summary>Supplies substitute account data to offline tests.</summary>
internal interface IQuikAccountReader : IAsyncDisposable
{
    event Action<TradingStream>? AccountChanged;

    Task<bool> ConnectedAsync(CancellationToken ct);

    Task<TradingInstrument> InstrumentAsync(InstrumentKey key, CancellationToken ct);

    Task<IReadOnlyList<OrderSnapshot>> OrdersAsync(TradingAccountProfile profile, InstrumentKey key, CancellationToken ct);

    Task<IReadOnlyList<ExecutionSnapshot>> TradesAsync(TradingAccountProfile profile, InstrumentKey key, CancellationToken ct);

    Task<AccountSnapshot> BalanceAsync(TradingAccountProfile profile, CancellationToken ct);

    Task<IReadOnlyList<PositionSnapshot>> PositionsAsync(TradingAccountProfile profile, InstrumentKey key, CancellationToken ct);
}

public sealed partial class QuikTradingService
{
    private readonly QuikConnectionPool.Lease? _lease;
    private readonly TimeSpan _timeout;
    private readonly ConcurrentDictionary<InstrumentKey, TradingInstrument> _instruments = new();
    private readonly ConcurrentDictionary<InstrumentKey, DateTimeOffset> _metadataLoaded = new();
    private readonly ConcurrentDictionary<InstrumentKey, bool> _subscriptions = new();
    private readonly SemaphoreSlim _initialization = new(1, 1);
    private readonly QuikOrderEventBuffer _orderEvents = new();
    private QuikSharp.Quik? _client;
    public event Action<OrderBookSnapshot>? BookChanged;

    /// <summary>Gets the transport lease owned by a terminal-backed instance.</summary>
    private QuikConnectionPool.Lease TerminalLease =>
        _lease ?? throw new InvalidOperationException("This QUIK instance has no terminal connection.");

    /// <summary>Initializes event ownership once, independently of other terminal consumers.</summary>
    private async Task<QuikSharp.Quik> ClientAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _initialization.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            if (_client is not null)
                return _client;

            _client = await TerminalLease.GetAsync(ct).ConfigureAwait(false);
            _client.Events.OnQuote += OnQuote;

            if (_profile is not null)
            {
                _client.Events.OnOrder += OnOrder;
                _client.Events.OnStopOrder += OnStopOrder;
                _client.Events.OnTrade += OnTrade;
                _client.Events.OnDepoLimit += OnDepoLimit;
                _client.Events.OnMoneyLimit += OnMoneyLimit;
                _client.Events.OnFuturesClientHolding += OnHolding;
                _client.Events.OnFuturesLimitChange += OnFuturesLimit;
            }

            return _client;
        }
        finally
        {
            _initialization.Release();
        }
    }

    /// <summary>Checks the broker connection as well as transport responsiveness.</summary>
    public async Task<bool> ConnectedAsync(CancellationToken ct = default)
    {
        try
        {
            bool connected = _accountReader is not null
                ? await _accountReader.ConnectedAsync(ct).ConfigureAwait(false)
                : await (await ClientAsync(ct).ConfigureAwait(false)).Service
                    .IsConnected((int)_timeout.TotalMilliseconds).WaitAsync(_timeout, ct).ConfigureAwait(false);

            Interlocked.Exchange(ref _connectionState, connected ? 2 : 1);
            if (!connected)
                Interlocked.Exchange(ref _tradePermission, 0);

            return connected;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            Interlocked.Exchange(ref _connectionState, 0);
            Interlocked.Exchange(ref _tradePermission, 0);
            throw;
        }
    }

    /// <summary>Loads pricing units without inventing absent monetary metadata.</summary>
    private async Task<TradingInstrument> ReadInstrumentAsync(InstrumentKey key, CancellationToken ct)
    {
        ValidateKey(key);

        if (_accountReader is not null)
        {
            var metadata = await _accountReader.InstrumentAsync(key, ct).ConfigureAwait(false);
            _instruments[key] = metadata;

            return metadata;
        }

        if (_instruments.TryGetValue(key, out var cached) &&
            DateTimeOffset.UtcNow - _metadataLoaded.GetValueOrDefault(key) < TimeSpan.FromSeconds(15))
            return cached;

        var client = await ClientAsync(ct);
        var info = await client.Class.GetSecurityInfo(key.Board, key.SecurityId).WaitAsync(_timeout, ct);

        if (info is null || info.LotSize <= 0 || info.MinPriceStep <= 0)
            throw new InvalidOperationException("QUIK: отсутствуют размер лота или шаг цены.");

        var description = new QuikSecurityDescription(info.ShortName, info.Name, info.LotSize, info.MinPriceStep,
            info.IsinCode, ParseDate(info.MatDate));
        var instrument = QuikInstrumentProvider.MapInstrument(key, description);
        var currency = NormalizeCurrency(await ParameterAsync(client, key, "CURRENCYID", ct));

        if (instrument is BondInstrument bond)
        {
            var face = await NumberAsync(client, key, "FACEVALUE", ct) ?? ParseNumber(info.FaceValue);
            var accrued = await NumberAsync(client, key, "ACCRUEDINT", ct);
            instrument = bond with { FaceValue = face, AccruedInterest = accrued };
        }
        else if (instrument is TraditionalFutureInstrument future)
        {
            var tickValue = await NumberAsync(client, key, "STEPPRICE", ct);
            var buyGo = await NumberAsync(client, key, "BUYDEPO", ct);
            var sellGo = await NumberAsync(client, key, "SELLDEPO", ct);

            instrument = future with
            {
                TickValue = tickValue,
                BuyCollateral = buyGo is > 0 && currency is not null ? new Money(buyGo.Value, currency) : null,
                SellCollateral = sellGo is > 0 && currency is not null ? new Money(sellGo.Value, currency) : null
            };
        }

        var min = await NumberAsync(client, key, "PRICEMIN", ct);
        var max = await NumberAsync(client, key, "PRICEMAX", ct);
        instrument = instrument with
        {
            Currency = instrument is BondInstrument ? NormalizeCurrency(info.FaceUnit) : currency,
            SettlementCurrency = currency,
            Limits = new OrderLimits { MinPrice = min, MaxPrice = max }
        };

        _instruments[key] = instrument;
        _metadataLoaded[key] = DateTimeOffset.UtcNow;

        return instrument;
    }

    /// <summary>Leaves unavailable optional parameters unknown instead of substituting RUB or a multiplier.</summary>
    private async Task<string?> ParameterAsync(QuikSharp.Quik client, InstrumentKey key, string parameter, CancellationToken ct)
    {
        try
        {
            // Request the parameter for this board and security, bounded by the client timeout and cancellation.
            var result = await client.Trading.GetParamEx2(key.Board, key.SecurityId, parameter).WaitAsync(_timeout, ct);

            if (result is null || string.IsNullOrWhiteSpace(result.ParamType) || result.ParamType == "0")
                return null; // A missing terminal response stays unknown.

            // CURRENCYID carries the currency code in ParamImage; ParamValue may only be a numeric id.
            if (parameter == "CURRENCYID")
            {
                // Prefer the displayed code and fall back to the raw value when the image is blank.
                var currency = string.IsNullOrWhiteSpace(result.ParamImage) ? result.ParamValue : result.ParamImage;

                // Blank text, "0", and an em dash mean the currency was not reported.
                return string.IsNullOrWhiteSpace(currency) || currency is "0" or "—" ? null : currency.Trim();
            }

            // Other parameters are read from ParamValue; blank text stays unknown.
            return string.IsNullOrWhiteSpace(result.ParamValue) ? null : result.ParamValue;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    /// <summary>Reads a numeric terminal parameter for key without guessing an absent value.</summary>
    private async Task<decimal?> NumberAsync(QuikSharp.Quik client, InstrumentKey key, string name, CancellationToken ct) =>
        ParseNumber(await ParameterAsync(client, key, name, ct).ConfigureAwait(false));

    /// <summary>Parses a QUIK parameter using its wire decimal format.</summary>
    private static decimal? ParseNumber(string? value) =>
        decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;

    /// <summary>Parses a terminal calendar date when its format and value are known.</summary>
    internal static DateOnly? ParseDate(string? value) =>
        DateOnly.TryParseExact(value, ["yyyyMMdd", "dd.MM.yyyy", "yyyy-MM-dd"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date) ? date : null;

    /// <summary>Normalizes common RUB aliases and preserves explicitly reported ISO codes.</summary>
    private static string? NormalizeCurrency(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "SUR" or "RUR" or "RUB" or "РУБ" => "RUB",
        { Length: 3 } code when code.All(char.IsAsciiLetterUpper) => code,
        _ => null
    };

    /// <summary>Formats a positive native identifier for reconciliation.</summary>
    private static string? OrderId(long id) => id > 0 ? id.ToString(CultureInfo.InvariantCulture) : null;

    /// <summary>Restores a subscription and waits for OnQuote; GetQuoteLevel2 RPC emits invalid correlated callbacks in QUIKSharp 2.0.0.</summary>
    public async Task<OrderBookSnapshot> BookAsync(InstrumentKey key, CancellationToken ct = default)
    {
        await ReadInstrumentAsync(key, ct);
        var client = await ClientAsync(ct);
        var lease = TerminalLease;
        var nextQuote = new TaskCompletionSource<OrderBookSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Completes this read from the matching event without retaining a second current snapshot.
        void ReceiveQuote(OrderBookSnapshot snapshot)
        {
            if (snapshot.Market.Instrument?.Key == key)
                nextQuote.TrySetResult(snapshot);
        }

        BookChanged += ReceiveQuote;

        try
        {
            await lease.BookGate.WaitAsync(ct).ConfigureAwait(false);

            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

                if (_subscriptions.TryAdd(key, true))
                    lease.RetainBook(key);

                if (!await client.OrderBook.IsSubscribed(key.Board, key.SecurityId).WaitAsync(_timeout, ct))
                {
                    if (!await client.OrderBook.Subscribe(key.Board, key.SecurityId).WaitAsync(_timeout, ct))
                        throw new InvalidOperationException("QUIK отклонил подписку стакана.");
                }
            }
            finally { lease.BookGate.Release(); }

            try { return await nextQuote.Task.WaitAsync(_timeout, ct).ConfigureAwait(false); }
            catch (TimeoutException) { throw new QuikQuoteWaitTimeoutException(); }
        }
        finally { BookChanged -= ReceiveQuote; }
    }

    /// <summary>Forwards only this reader's instruments; snapshots are detached from native arrays.</summary>
    private void OnQuote(QuikSharp.DataStructures.OrderBook book)
    {
        var key = Key(book.class_code, book.sec_code);

        if (_subscriptions.ContainsKey(key) && _instruments.TryGetValue(key, out var instrument))
        {
            var snapshot = MapBook(book, instrument);
            BookChanged?.Invoke(snapshot);
        }
    }

    /// <summary>Discovers account details from the terminal's trading accounts and limits.</summary>
    public Task<IReadOnlyList<QuikAccountDetails>> DiscoverAccountDetailsAsync(CancellationToken ct = default) =>
        DiscoverAccountDetailsAsync(null, ct);

    /// <summary>Reads only the tables needed to discover routing for the requested class.</summary>
    internal async Task<IReadOnlyList<QuikAccountDetails>> DiscoverAccountDetailsAsync(string? tradingClass, CancellationToken ct)
    {
        var client = await ClientAsync(ct);
        var accounts = await client.Class.GetTradeAccounts().WaitAsync(_timeout, ct);
        var includeCash = tradingClass != "SPBFUT";
        var includeFutures = tradingClass is null or "SPBFUT";
        var deposits = includeCash ? await client.Trading.GetDepoLimits().WaitAsync(_timeout, ct) : [];
        var money = includeCash ? await client.Trading.GetMoneyLimits().WaitAsync(_timeout, ct) : [];
        var futures = includeFutures ? await client.Trading.GetFuturesClientLimits().WaitAsync(_timeout, ct) : [];
        var orders = includeFutures ? await client.Orders.GetOrders().WaitAsync(_timeout, ct) : [];
        var trades = includeFutures ? await client.Trading.GetTrades().WaitAsync(_timeout, ct) : [];
        var result = new List<QuikAccountDetails>();

        foreach (var account in accounts)
        {
            foreach (var board in MoexMarkets.Boards.Keys.Where(board => board != "SPBFUT" &&
                (tradingClass is null || board == tradingClass) && MoexMarkets.HasBoard(account.ClassCodes, board)))
            {
                foreach (var deposit in deposits.Where(d => d.FirmId == account.Firmid && d.TrdAccId == account.TrdaccId))
                    result.Add(new(account.Firmid, deposit.ClientCode ?? "", account.TrdaccId, (int)deposit.LimitKindInt, board));

                // Empty portfolios can still have cash limits; the user explicitly selects an account/client tuple.
                foreach (var cash in money.Where(m => m.FirmId == account.Firmid))
                    result.Add(new(account.Firmid, cash.ClientCode ?? "", account.TrdaccId, cash.LimitKind, board));
            }

            if (!includeFutures || !MoexMarkets.HasBoard(account.ClassCodes, "SPBFUT"))
                continue;

            var clients = orders.Where(o => o.FirmId == account.Firmid && o.Account == account.TrdaccId).Select(o => o.ClientCode)
                .Concat(trades.Where(t => t.FirmId == account.Firmid && t.Account == account.TrdaccId).Select(t => t.ClientCode))
                .Where(c => c is not null).Distinct().ToList();

            if (clients.Count == 0)
            {
                try
                {
                    clients.Add(await client.Trading.GetClientCodeByTrdAcc(account.Firmid, account.TrdaccId).WaitAsync(_timeout, ct) ?? "");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { clients.Add(""); }
            }

            foreach (var limit in futures.Where(f => f.FirmId == account.Firmid && f.TrdAccId == account.TrdaccId))
                foreach (var code in clients)
                    result.Add(new(account.Firmid, code, account.TrdaccId, limit.LimitType, "SPBFUT"));
        }

        return result.Distinct().ToArray();
    }

    /// <summary>Reads normal and conditional orders into separate identities, including external orders.</summary>
    private async Task<IReadOnlyList<OrderSnapshot>> ReadOrdersAsync(InstrumentKey key, CancellationToken ct)
    {
        var profile = RequireProfile();

        if (_accountReader is not null)
            return await _accountReader.OrdersAsync(profile, key, ct).ConfigureAwait(false);

        var client = await ClientAsync(ct);
        var route = profile.Quik!;
        var started = _orderEvents.Version;
        var orders = await client.Orders.GetOrders(key.Board, key.SecurityId).WaitAsync(_timeout, ct);
        var stops = await client.StopOrders.GetStopOrders(key.Board, key.SecurityId).WaitAsync(_timeout, ct);
        var accounts = await client.Class.GetTradeAccounts().WaitAsync(_timeout, ct);
        var firms = accounts.Where(a => a.TrdaccId == route.TradeAccount && MoexMarkets.HasBoard(a.ClassCodes, key.Board))
            .Select(a => a.Firmid).Distinct().ToArray();

        if (firms.Length != 1 || firms[0] != route.FirmId)
            throw new InvalidOperationException("QUIK: невозможно однозначно определить фирму условных заявок.");

        var snapshot = orders.Where(o => Matches(route, o.FirmId, o.Account, o.ClientCode) && o.ClassCode == key.Board && o.SecCode == key.SecurityId)
            .Select(o => MapOrder(o, key))
            .Concat(stops.Where(s => s.Account == route.TradeAccount && s.ClientCode == route.ClientCode && s.ClassCode == key.Board && s.SecCode == key.SecurityId)
                .Select(s => MapStop(s, key))).ToArray();

        var merged = _orderEvents.Merge(route, key, snapshot, started);
        try { QuikTransactionJournal.Default.Reconcile(Account, key, merged); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
        }

        return merged;
    }

    /// <summary>Reads executions using account and listing filters before de-duplicating trade identifiers.</summary>
    public async Task<IReadOnlyList<ExecutionSnapshot>> FetchMyTradesAsync(InstrumentKey key, CancellationToken ct = default)
    {
        ValidateInstrument(key);
        var profile = RequireProfile();

        if (_accountReader is not null)
            return await _accountReader.TradesAsync(profile, key, ct).ConfigureAwait(false);

        var client = await ClientAsync(ct);
        var trades = await client.Trading.GetTrades(key.Board, key.SecurityId).WaitAsync(_timeout, ct);

        return trades.Where(t => Matches(profile.Quik!, t.FirmId, t.Account, t.ClientCode) && t.ClassCode == key.Board && t.SecCode == key.SecurityId)
            .GroupBy(t => t.TradeNum).Select(g => g.Last())
            .Select(t => new ExecutionSnapshot(t.TradeNum.ToString(CultureInfo.InvariantCulture), new(key, t.OrderNum.ToString(CultureInfo.InvariantCulture)),
                (t.Flags & QuikSharp.DataStructures.Transaction.OrderTradeFlags.IsSell) != 0 ? OrderSide.Sell : OrderSide.Buy,
                t.Quantity, (decimal)t.Price, Timestamp(t.QuikDateTime))).ToArray();
    }

    /// <summary>Uses the selected limit kind; futures collateral and stock cash remain distinct.</summary>
    public async Task<AccountSnapshot> FetchBalanceAsync(CancellationToken ct = default)
    {
        var profile = RequireProfile();

        if (_accountReader is not null)
            return await _accountReader.BalanceAsync(profile, ct).ConfigureAwait(false);

        var client = await ClientAsync(ct);

        if (!await ConnectedAsync(ct))
            throw new InvalidOperationException("QUIK не подключён к брокеру.");

        var route = profile.Quik!;
        var context = Account;
        var accounts = await client.Class.GetTradeAccounts().WaitAsync(_timeout, ct);
        var boards = MoexMarkets.Boards.Where(entry => entry.Value == profile.Market).Select(entry => entry.Key);

        if (!accounts.Any(a => a.Firmid == route.FirmId && a.TrdaccId == route.TradeAccount && boards.Any(board => MoexMarkets.HasBoard(a.ClassCodes, board))))
            throw new InvalidOperationException("QUIK не вернул выбранный торговый счёт для этого класса инструментов.");

        if (profile.Market == TradingMarket.MoexFutures)
        {
            var limits = await client.Trading.GetFuturesClientLimits().WaitAsync(_timeout, ct);
            var selected = limits.Where(l => l.FirmId == route.FirmId && l.TrdAccId == route.TradeAccount && l.LimitType == route.LimitKind).ToArray();

            return new(context, [], null, selected.Select(l => new MarginSnapshot(l.CurrCode,
                Equity: (decimal)l.CbpLimit, AvailableFunds: (decimal)(l.CbpLimit - l.CbpLUsed),
                InitialMargin: (decimal)l.CbpLUsedForPositions, VariationMargin: (decimal)l.VarMargin)).ToArray(), DateTimeOffset.UtcNow);
        }

        var money = await client.Trading.GetMoneyLimits().WaitAsync(_timeout, ct);
        var balances = money.Where(m => m.FirmId == route.FirmId && m.ClientCode == route.ClientCode && m.LimitKind == route.LimitKind)
            .GroupBy(m => (m.CurrCode, m.Tag)).Select(g => g.Last())
            .Select(m => new AccountBalance(m.CurrCode, (decimal)m.CurrentBal, (decimal)(m.CurrentBal - m.Locked), (decimal)m.Locked)).ToArray();

        return new(context, balances, null, null, DateTimeOffset.UtcNow);
    }

    /// <summary>Reads signed terminal holdings and converts share units to the same lots used in orders.</summary>
    public async Task<IReadOnlyList<PositionSnapshot>> FetchPositionsAsync(InstrumentKey key, CancellationToken ct = default)
    {
        ValidateInstrument(key);
        var profile = RequireProfile();

        if (_accountReader is not null)
            return await _accountReader.PositionsAsync(profile, key, ct).ConfigureAwait(false);

        var client = await ClientAsync(ct);
        var route = profile.Quik!;
        var instrument = await ReadInstrumentAsync(key, ct).ConfigureAwait(false);
        decimal quantity;
        decimal? average;
        decimal? available = null;

        if (instrument is TraditionalFutureInstrument)
        {
            var holding = await client.Trading.GetFuturesHolding(route.FirmId, route.TradeAccount, key.SecurityId, route.LimitKind).WaitAsync(_timeout, ct);

            if (holding is null)
                return [];

            quantity = (decimal)holding.totalNet;
            average = (decimal)holding.avrPosnPrice;
        }
        else
        {
            if (instrument is not SecurityInstrument { LotSize: > 0 and { } lotSize })
                throw new InvalidOperationException("QUIK: отсутствует размер лота.");

            var holdings = await client.Trading.GetDepoLimits().WaitAsync(_timeout, ct);
            var holding = holdings.SingleOrDefault(h => h.FirmId == route.FirmId && h.TrdAccId == route.TradeAccount &&
                h.ClientCode == route.ClientCode && h.LimitKindInt == route.LimitKind && h.SecCode == key.SecurityId);

            if (holding is null)
                return [];

            quantity = holding.CurrentBalance / lotSize;
            average = instrument is BondInstrument ? null : (decimal)holding.AweragePositionPrice;
            available = quantity >= 0
                ? Math.Max(0, holding.CurrentBalance - holding.LockedSell) / lotSize
                : Math.Max(0, -holding.CurrentBalance - holding.LockedBuy) / lotSize;
        }

        if (quantity == 0)
            return [];

        var side = quantity > 0 ? PositionSide.Long : PositionSide.Short;
        return [new PositionSnapshot(key, side, Math.Abs(quantity), instrument.QuantityUnit, average is > 0 ? average : null,
            Hedged: false, AvailableQuantity: available)];
    }

    /// <summary>Keeps every account discriminator explicit instead of accepting partial routing matches.</summary>
    internal static bool Matches(QuikAccountOptions route, string firm, string account, string client) =>
        firm == route.FirmId && account == route.TradeAccount && client == route.ClientCode;

    /// <summary>Uses the configured terminal endpoint as connection identity, not a profile display name.</summary>
    internal static TradingAccountContext Context(TradingAccountProfile profile) => new(
        $"quik:{profile.Quik!.Host}:{profile.Quik.Port}",
        $"{profile.Quik.FirmId}/{profile.Quik.TradeAccount}/{profile.Quik.ClientCode}/{profile.Quik.LimitKind}",
        "MOEX", profile.Environment, profile.Market);

    /// <summary>Maps the native trading class without treating an identically named security as the same listing.</summary>
    internal static InstrumentKey Key(string board, string security) => MoexMarkets.Key(board, security);

    /// <summary>Rejects unsupported boards before any read or subscription.</summary>
    private static void ValidateKey(InstrumentKey key)
    {
        if (key.Venue != "MOEX" || !MoexMarkets.Boards.ContainsKey(key.Board) || Key(key.Board, key.SecurityId) != key)
            throw new NotSupportedException("Торговый класс QUIK не поддерживается.");
    }

    /// <summary>Copies, sorts and groups levels; QUIK Level II quantities already use lots/contracts.</summary>
    internal static OrderBookSnapshot MapBook(QuikSharp.DataStructures.OrderBook book, TradingInstrument instrument) => new(
        new(instrument.Symbol, instrument.QuantityUnit == QuantityUnit.Contracts ? "contracts" : "lots",
            instrument.Currency ?? "—", instrument.PriceStep!.Value, instrument),
        (book.bid ?? []).Select(l => new OrderBookLevel((decimal)l.price, (decimal)l.quantity)).GroupBy(l => l.Price)
            .Select(g => new OrderBookLevel(g.Key, g.Sum(l => l.Amount))).OrderByDescending(l => l.Price).ToArray(),
        (book.offer ?? []).Select(l => new OrderBookLevel((decimal)l.price, (decimal)l.quantity)).GroupBy(l => l.Price)
            .Select(g => new OrderBookLevel(g.Key, g.Sum(l => l.Amount))).OrderBy(l => l.Price).ToArray(), DateTimeOffset.UtcNow);

    /// <summary>Preserves exchange identity and partial fill amounts for regular orders.</summary>
    internal static OrderSnapshot MapOrder(NativeOrder order, InstrumentKey key) => new(
        new(key, order.OrderNum.ToString(CultureInfo.InvariantCulture)), OrderId(order.TransID),
        order.Operation == Operation.Sell ? OrderSide.Sell : OrderSide.Buy,
        (order.Flags & QuikSharp.DataStructures.Transaction.OrderTradeFlags.IsLimit) != 0 ? OrderType.Limit : OrderType.Market,
        State(order.State), order.Quantity, order.Quantity - order.Balance, order.Balance, order.Price, null,
        Timestamp(order.Datetime), DateTimeOffset.UtcNow);

    /// <summary>Conditional identity remains separate even when the terminal reuses a numeric order identifier.</summary>
    internal static OrderSnapshot MapStop(StopOrder stop, InstrumentKey key) => new(
        new(key, stop.OrderNum.ToString(CultureInfo.InvariantCulture), OrderCategory.Conditional), OrderId(stop.TransId),
        stop.Operation == Operation.Sell ? OrderSide.Sell : OrderSide.Buy,
        stop.Price == 0 ? OrderType.Stop : OrderType.StopLimit, State(stop.State), stop.Quantity,
        stop.FilledQuantity, stop.Quantity - stop.FilledQuantity, stop.Price == 0 ? null : stop.Price, null,
        null, DateTimeOffset.UtcNow, Trigger: stop.ConditionPrice,
        TakeProfit: stop.StopOrderType is StopOrderType.TakeProfit or StopOrderType.TakeProfitStopLimit,
        SecondaryTrigger: stop.ConditionPrice2 != 0 ? stop.ConditionPrice2 : null,
        LinkedOrder: stop.LinkedOrder > 0 ? new OrderReference(key, OrderId(stop.LinkedOrder)!) : null);

    /// <summary>Records the newer native order state before waking account readers.</summary>
    private void OnOrder(NativeOrder order)
    {
        _orderEvents.Add(order.FirmId, order.Account, order.ClientCode, MapOrder(order, Key(order.ClassCode, order.SecCode)));
        OnAccountChanged(TradingStream.Orders);
    }

    /// <summary>Uses account/client routing for callbacks whose native structure has no firm field.</summary>
    private void OnStopOrder(StopOrder order)
    {
        _orderEvents.Add(null, order.Account, order.ClientCode, MapStop(order, Key(order.ClassCode, order.SecCode)));
        OnAccountChanged(TradingStream.Orders);
    }

    /// <summary>Wakes execution readers; IDs are reconciled by the account session.</summary>
    private void OnTrade(NativeTrade trade) => OnAccountChanged(TradingStream.MyTrades);

    /// <summary>Wakes balance readers when equity holdings change.</summary>
    private void OnDepoLimit(DepoLimitEx limit) => OnAccountChanged(TradingStream.Balance);

    /// <summary>Wakes balance readers when cash limits change.</summary>
    private void OnMoneyLimit(MoneyLimitEx limit) => OnAccountChanged(TradingStream.Balance);

    /// <summary>Wakes balance readers when a derivative holding changes.</summary>
    private void OnHolding(FuturesClientHolding holding) => OnAccountChanged(TradingStream.Balance);

    /// <summary>Wakes collateral readers when futures limits change.</summary>
    private void OnFuturesLimit(FuturesLimits limit) => OnAccountChanged(TradingStream.Balance);

    /// <summary>Uses Moscow exchange time rather than the workstation's local timezone.</summary>
    private static DateTimeOffset Timestamp(QuikDateTime? value)
    {
        if (value is null || value.year < 1970 || value.month is < 1 or > 12 || value.day < 1)
            return DateTimeOffset.MinValue;

        try { return new(value.year, value.month, value.day, value.hour, value.min, value.sec, TimeSpan.FromHours(3)); }
        catch (ArgumentOutOfRangeException) { return DateTimeOffset.MinValue; }
    }

    /// <summary>Maps terminal state without inventing pending exchange acknowledgements.</summary>
    private static OrderState State(QuikSharp.DataStructures.State state) => state switch
    {
        QuikSharp.DataStructures.State.Active => OrderState.Open,
        QuikSharp.DataStructures.State.Canceled => OrderState.Canceled,
        QuikSharp.DataStructures.State.Completed => OrderState.Filled,
        _ => OrderState.Unknown
    };

    /// <summary>Unsubscribes only after the final listing consumer leaves the shared terminal.</summary>
    public async Task ReleaseBookAsync(InstrumentKey key)
    {
        var lease = TerminalLease;
        await lease.BookGate.WaitAsync().ConfigureAwait(false);

        try
        {
            if (_subscriptions.TryRemove(key, out _) && lease.ReleaseBook(key) && _client is { } client)
            {
                try
                {
                    await client.OrderBook.Unsubscribe(key.Board, key.SecurityId).WaitAsync(_timeout).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // A disconnected terminal releases subscriptions when its transport closes.
                }
            }
        }
        finally
        {
            lease.BookGate.Release();
        }
    }

    /// <summary>Detaches native callbacks and releases depth subscriptions before dropping the terminal lease.</summary>
    private async ValueTask DisposeTerminalAsync()
    {
        var lease = TerminalLease;
        await _initialization.WaitAsync().ConfigureAwait(false);

        try
        {
            if (_client is { } client)
            {
                client.Events.OnQuote -= OnQuote;

                if (_profile is not null)
                {
                    client.Events.OnOrder -= OnOrder;
                    client.Events.OnStopOrder -= OnStopOrder;
                    client.Events.OnTrade -= OnTrade;
                    client.Events.OnDepoLimit -= OnDepoLimit;
                    client.Events.OnMoneyLimit -= OnMoneyLimit;
                    client.Events.OnFuturesClientHolding -= OnHolding;
                    client.Events.OnFuturesLimitChange -= OnFuturesLimit;
                }
            }
        }
        finally
        {
            _initialization.Release();
        }

        // Wait for a subscription that passed the disposal check while holding the gate.
        IReadOnlyCollection<InstrumentKey> subscribedKeys;
        await lease.BookGate.WaitAsync().ConfigureAwait(false);

        try
        {
            subscribedKeys = _subscriptions.Keys.ToArray();
        }
        finally
        {
            lease.BookGate.Release();
        }

        try
        {
            foreach (var key in subscribedKeys)
                await ReleaseBookAsync(key).ConfigureAwait(false);
        }
        finally
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>Distinguishes a quiet quote stream from a failed terminal RPC.</summary>
internal sealed class QuikQuoteWaitTimeoutException : TimeoutException
{
    /// <summary>Reports waiting for real data without fabricating an empty depth snapshot.</summary>
    internal QuikQuoteWaitTimeoutException() : base("QUIK: ожидание события OnQuote.") { }
}
