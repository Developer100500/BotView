using BotView.Models;

namespace BotView.Services.Trading;

/// <summary>Owns private subscriptions, held entries and protection for one account profile.</summary>
public sealed partial class TradingAccountSession : IAsyncDisposable
{
    private readonly ITradingService _service;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _tracking = new(1, 1);
    private readonly SemaphoreSlim _quikAuthorization = new(1, 1);
    private bool _quikAuthorizationSet;
    private readonly object _sync = new();
    private readonly Dictionary<InstrumentKey, OrderInputCalculator> _orderInputs = new();
    private readonly Dictionary<OrderReference, OrderSnapshot> _orders = new();
    private readonly Dictionary<(OrderReference Order, string Id), ExecutionSnapshot> _executions = new();
    private readonly Dictionary<InstrumentKey, IReadOnlyList<PositionSnapshot>> _positions = new();
    private bool? _hedged;
    private bool _positionModeLoaded;
    private readonly List<Task> _workers = new();
    private readonly Dictionary<(TradingStream Stream, InstrumentKey? Key), Resource> _resources = new();
    private readonly TimeSpan _pollInterval;
    private AccountSnapshot? _balance;
    private string _message = "Connecting account…";
    private bool _connected;
    private bool _disposed;

    public TradingAccountContext Account => _service.Account;

    public bool CanExecuteTrades => _service.CanExecuteTrades;
    public bool CanAuthorizeTrading => _service is Integrations.Quik.QuikTradingService { CanAuthorizeTrading: true };

    /// <summary>Changes explicit QUIK execution permission for the active account under cancellation token ct.</summary>
    public Task AuthorizeTradingAsync(bool enabled, CancellationToken ct, InstrumentKey? listing = null) =>
        SetQuikAuthorizationAsync(enabled, automatic: false, listing, ct);

    /// <summary>Prepares the verified terminal route once, respecting an explicit disable in any book.</summary>
    internal Task PrepareQuikTradingAsync(InstrumentKey listing, CancellationToken ct) =>
        SetQuikAuthorizationAsync(enabled: true, automatic: true, listing, ct);

    /// <summary>Serializes manual and automatic permission changes for the shared account session.</summary>
    private async Task SetQuikAuthorizationAsync(bool enabled, bool automatic, InstrumentKey? listing, CancellationToken ct)
    {
        if (_service is not Integrations.Quik.QuikTradingService quik)
            throw new NotSupportedException("Разрешение предназначено для QUIK.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        await _quikAuthorization.WaitAsync(linked.Token).ConfigureAwait(false);

        try
        {
            if (automatic && _quikAuthorizationSet)
                return;

            await quik.AuthorizeAsync(enabled, linked.Token, listing).ConfigureAwait(false);
            _quikAuthorizationSet = true;
        }
        finally
        {
            _quikAuthorization.Release();
        }
    }

    /// <summary>Returns execution capabilities for the selected listing key.</summary>
    public TradingCapabilities Capabilities(InstrumentKey key)
    {
        var capabilities = _service.GetCapabilities(key);

        return capabilities == TradingCapabilities.None && !MoexMarkets.IsMoex(Account.Market)
            ? TradingCapabilityDefaults.Crypto(Account.Market) : capabilities;
    }

    /// <summary>Owns the adapter; an injectable polling interval keeps session tests deterministic and fast.</summary>
    public TradingAccountSession(ITradingService service, TimeSpan? pollInterval = null)
    {
        _service = service;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(2);
    }

    /// <summary>Copies the shared display collections without exposing mutable caches.</summary>
    public TradingAccountState Current
    {
        get
        {
            lock (_sync)
            {
                var balance = _balance is null ? null : _balance with { Positions = _positions.Values.SelectMany(p => p).ToArray() };
                var message = _resources.Values.Select(r => r.Error).FirstOrDefault(e => e is not null) ?? _message;

                var connected = _service is Integrations.Quik.QuikTradingService quik ? _connected && quik.BrokerConnected : _connected;
                if (_service is Integrations.Quik.QuikTradingService terminal && _connected && !connected)
                    message = terminal.ConnectionStatus;

                return new(message, _orders.Values.ToArray(), _executions.Values.OrderByDescending(e => e.ExecutedAt).Take(100).ToArray(),
                    balance, connected && !_stop.IsCancellationRequested);
            }
        }
    }

    /// <summary>Reads the session mode on first connection, then starts resources once per tracked instrument.</summary>
    public async Task TrackAsync(InstrumentKey key, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        await _tracking.WaitAsync(linked.Token).ConfigureAwait(false);

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            lock (_sync) if (_orderInputs.ContainsKey(key))
                return;

            var instrument = await _service.FetchInstrumentAsync(key, linked.Token).ConfigureAwait(false);
            // Authentication is independent of order/execution endpoint availability.
            var balance = await _service.FetchBalanceAsync(linked.Token).ConfigureAwait(false);

            if ((Account.Market == TradingMarket.UsdtFutures || MoexMarkets.IsMoex(Account.Market)) && !_positionModeLoaded)
            {
                bool? hedged = null;

                try
                {
                    hedged = await _service.FetchPositionModeAsync(key, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (linked.Token.IsCancellationRequested) { throw; }
                catch (Exception ex) { Report(ex); }

                lock (_sync)
                {
                    _hedged = hedged;
                    _positionModeLoaded = true;
                }
            }

            lock (_sync)
            {
                var first = _orderInputs.Count == 0;
                _orderInputs[key] = new OrderInputCalculator(_service, instrument);
                _balance = balance;
                _connected = true;

                if (_message == "Connecting account…")
                    _message = "Connected";

                StartResource(TradingStream.Orders, key);
                StartResource(TradingStream.MyTrades, key);

                if (first)
                    StartResource(TradingStream.Balance, key);
                if (Account.Market == TradingMarket.UsdtFutures || MoexMarkets.IsMoex(Account.Market))
                    _workers.Add(Task.Run(() => PollPositionsAsync(key)));
            }
        }
        finally { _tracking.Release(); }
    }

    /// <summary>Starts independent watchers and fallback polling for a single display resource.</summary>
    private void StartResource(TradingStream stream, InstrumentKey key)
    {
        var resource = new Resource();
        _resources[(stream, stream == TradingStream.Balance ? null : key)] = resource;
        _workers.Add(Task.Run(() => PollAsync(stream, key, resource)));

        if (_service.SupportsStream(stream))
            _workers.Add(Task.Run(() => WatchAsync(stream, key, resource)));
    }

    /// <summary>Tracks stream health and prevents a slow REST snapshot from overwriting a newer stream batch.</summary>
    private sealed class Resource
    {
        public bool Healthy;
        public long Version;
        public string? Error;
    }

    /// <summary>Refreshes only when the corresponding stream is unsupported or disconnected.</summary>
    private async Task PollAsync(TradingStream stream, InstrumentKey key, Resource resource)
    {
        var initial = true;

        while (!_stop.IsCancellationRequested)
        {
            try
            {
                bool poll;

                lock (_sync) poll = initial || !resource.Healthy;

                if (poll)
                    await SnapshotAsync(stream, key, resource).ConfigureAwait(false);

                initial = false;
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            catch (Exception ex) { Report(ex); }

            try { await Task.Delay(_pollInterval, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Reads one REST resource and publishes it unless a newer private event already arrived.</summary>
    private async Task SnapshotAsync(TradingStream stream, InstrumentKey key, Resource resource)
    {
        long version;

        lock (_sync) version = resource.Version;

        object result = stream switch
        {
            TradingStream.Orders => await _service.FetchOpenOrdersAsync(key, _stop.Token).ConfigureAwait(false),
            TradingStream.MyTrades => await _service.FetchMyTradesAsync(key, _stop.Token).ConfigureAwait(false),
            _ => await _service.FetchBalanceAsync(_stop.Token).ConfigureAwait(false)
        };

        lock (_sync)
        {
            if (version != resource.Version)
                return;

            Apply(stream, key, result, snapshot: true);
            resource.Version++;
            _message = "Connected";
        }
    }

    /// <summary>Restarts read-only streams and refreshes their snapshots after reconnection.</summary>
    private async Task WatchAsync(TradingStream stream, InstrumentKey key, Resource resource)
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                object result = stream switch
                {
                    TradingStream.Orders => await _service.WatchOrdersAsync(key, _stop.Token).ConfigureAwait(false),
                    TradingStream.MyTrades => await _service.WatchMyTradesAsync(key, _stop.Token).ConfigureAwait(false),
                    _ => await _service.WatchBalanceAsync(_stop.Token).ConfigureAwait(false)
                };
                bool recovered;

                lock (_sync)
                {
                    recovered = !resource.Healthy;
                    resource.Healthy = true;
                    resource.Error = null;
                    resource.Version++;
                    Apply(stream, key, result, snapshot: false);
                }

                if (recovered)
                    await SnapshotAsync(stream, key, resource).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                lock (_sync)
                {
                    resource.Healthy = false;
                    resource.Error = $"{stream} stream unavailable; updating via REST. {TradingErrorText.FromException(ex)}";
                }

                Report(ex);

                try { await Task.Delay(_pollInterval, _stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    /// <summary>Merges detached display data; terminal private events cannot reopen an order from an older batch.</summary>
    private void Apply(TradingStream stream, InstrumentKey key, object value, bool snapshot)
    {
        if (stream == TradingStream.Orders)
        {
            var orders = (IReadOnlyList<OrderSnapshot>)value;

            if (snapshot)
            {
                var ids = orders.Select(o => o.Reference).ToHashSet();

                foreach (var id in _orders.Where(p => p.Key.Instrument == key && !Terminal(p.Value.State) && !ids.Contains(p.Key) &&
                        (!MoexMarkets.IsMoex(Account.Market) || p.Value.State != OrderState.Pending))
                    .Select(p => p.Key).ToArray()) _orders.Remove(id);
            }

            foreach (var order in orders)
            {
                if (_orders.TryGetValue(order.Reference, out var old) &&
                    (old.UpdatedAt > order.UpdatedAt || Terminal(old.State) && !Terminal(order.State)))
                    continue;

                _orders[order.Reference] = order;
            }

            foreach (var id in _orders.Values.Where(o => Terminal(o.State)).OrderByDescending(o => o.UpdatedAt)
                .Skip(500).Select(o => o.Reference).ToArray()) _orders.Remove(id);
        }
        else if (stream == TradingStream.MyTrades)
        {
            foreach (var fill in (IReadOnlyList<ExecutionSnapshot>)value) _executions[(fill.Order, fill.ExecutionId)] = fill;

            foreach (var id in _executions.OrderByDescending(p => p.Value.ExecutedAt).Skip(500).Select(p => p.Key).ToArray())
                _executions.Remove(id);
        }
        else _balance = (AccountSnapshot)value;
    }

    /// <summary>Refreshes positions independently when there is no dedicated private position stream.</summary>
    private async Task PollPositionsAsync(InstrumentKey key)
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var positions = await _service.FetchPositionsAsync(key, _stop.Token).ConfigureAwait(false);

                lock (_sync)
                {
                    _positions[key] = positions;
                }

                if (MoexMarkets.IsMoex(Account.Market))
                {
                    var updated = await _service.FetchInstrumentAsync(key, _stop.Token).ConfigureAwait(false);
                    lock (_sync)
                    {
                        if (_orderInputs[key].Instrument != updated)
                            _orderInputs[key] = new OrderInputCalculator(_service, updated);
                    }
                }

                if (_rules.ContainsKey(key))
                    await ProtectAsync(key).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            catch (Exception ex) { Report(ex); }

            try { await Task.Delay(_pollInterval, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>Publishes a safe display error while allowing supported operations to remain usable.</summary>
    private void Report(Exception error)
    {
        lock (_sync) _message = TradingErrorText.FromException(error);
    }

    /// <summary>Returns the position mode read once on the first connection, shared by all session instruments.</summary>
    public bool? Hedged
    {
        get
        {
            lock (_sync)
            {
                return _hedged;
            }
        }
    }

    /// <summary>Returns the input calculator created from the tracked instrument metadata.</summary>
    public OrderInputCalculator GetOrderInputCalculator(InstrumentKey key)
    {
        lock (_sync)
        {
            return _orderInputs[key];
        }
    }

    /// <summary>Sends one explicit limit request and schedules a read-only refresh.</summary>
    public Task<OrderSnapshot> CreateLimitOrderAsync(LimitOrderRequest request, CancellationToken ct = default) =>
        SubmitOrderAsync(request.Instrument, token => _service.CreateLimitOrderAsync(request with { Hedged = Hedged }, token), ct);

    /// <summary>Sends one explicit market request and schedules a read-only refresh.</summary>
    public Task<OrderSnapshot> CreateMarketOrderAsync(MarketOrderRequest request, CancellationToken ct = default) =>
        SubmitOrderAsync(request.Instrument, token => _service.CreateMarketOrderAsync(request with { Hedged = Hedged }, token), ct,
            trackEntry: !request.CloseNetPosition);

    /// <summary>Values quantity at price using the metadata tracked for key.</summary>
    public Money? ValueOf(InstrumentKey key, decimal quantity, decimal price) =>
        GetOrderInputCalculator(key).MonetaryValue(quantity, price);

    /// <summary>Allows dispatch only for a tracked instrument on a writable, active session.</summary>
    private async Task<OrderSnapshot> SubmitOrderAsync(InstrumentKey instrument,
        Func<CancellationToken, Task<OrderSnapshot>> submit, CancellationToken ct, bool trackEntry = true)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        linked.Token.ThrowIfCancellationRequested();

        if (!CanExecuteTrades)
        {
            throw new NotSupportedException("The selected connection is read-only.");
        }

        lock (_sync)
        {
            if (!_orderInputs.ContainsKey(instrument))
            {
                throw new TradingServiceException(new TradingError("InstrumentNotTracked",
                    "The trading session is not connected to this instrument. No order was sent."));
            }
        }

        linked.Token.ThrowIfCancellationRequested();
        await using var mutation = await EnterQuikMutationAsync(instrument, linked.Token).ConfigureAwait(false);
        var order = await submit(linked.Token).ConfigureAwait(false);
        if (trackEntry)
            TrackQuikEntry(order);

        lock (_sync) _orders[order.Reference] = order;

        await RefreshAfterActionAsync(instrument, linked.Token).ConfigureAwait(false);

        return order;
    }

    /// <summary>Requests cancellation once, then refreshes exchange data without assuming final cancellation.</summary>
    public async Task<OrderSnapshot> CancelOrderAsync(OrderReference reference, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        linked.Token.ThrowIfCancellationRequested();
        await using var mutation = await EnterQuikMutationAsync(reference.Instrument, linked.Token).ConfigureAwait(false);
        var order = await _service.CancelOrderAsync(reference, linked.Token).ConfigureAwait(false);

        lock (_sync) _orders[order.Reference] = order;

        await RefreshAfterActionAsync(reference.Instrument, linked.Token).ConfigureAwait(false);

        return order;
    }

    /// <summary>Sends request through the conditional channel and refreshes the account view.</summary>
    internal Task<OrderSnapshot> CreateConditionalOrderAsync(ConditionalOrderRequest request, CancellationToken ct = default) =>
        SubmitOrderAsync(request.Instrument, token => _service.CreateConditionalOrderAsync(request, token), ct);

    /// <summary>Changes futures leverage once and refreshes the account data after acknowledgement.</summary>
    public async Task SetLeverageAsync(InstrumentKey key, int leverage, CancellationToken ct = default)
    {
        _stop.Token.ThrowIfCancellationRequested();
        await _service.SetLeverageAsync(key, leverage, ct).ConfigureAwait(false);
        await RefreshAfterActionAsync(key, ct).ConfigureAwait(false);
    }

    /// <summary>Refreshes display state after a successful action; a refresh error does not change the action's result.</summary>
    private async Task RefreshAfterActionAsync(InstrumentKey key, CancellationToken ct)
    {
        try
        {
            foreach (var stream in Enum.GetValues<TradingStream>())
            {
                Resource? resource;

                lock (_sync) _resources.TryGetValue((stream, stream == TradingStream.Balance ? null : key), out resource);

                if (resource is not null)
                    await SnapshotAsync(stream, key, resource).ConfigureAwait(false);
            }

            if (Account.Market == TradingMarket.UsdtFutures || MoexMarkets.IsMoex(Account.Market))
            {
                var positions = await _service.FetchPositionsAsync(key, ct).ConfigureAwait(false);

                lock (_sync)
                {
                    _positions[key] = positions;
                }
            }
        }
        catch (Exception ex) { Report(ex); }
    }

    /// <summary>Fetches and freezes the current list before the UI asks the user to confirm cancellation.</summary>
    public async Task<CancelBatch> PrepareCancelAllAsync(InstrumentKey key, CancellationToken ct = default) =>
        new(Account, key, (await _service.FetchOpenOrdersAsync(key, ct).ConfigureAwait(false)).Select(o => o.Reference).ToArray());

    /// <summary>Freezes orders for key, uses confirm for limit-only command, and checks current before writes.</summary>
    internal async Task<string> ExitAsync(InstrumentKey key, BookCommand command,
        Func<string, bool> confirm, Func<bool> current)
    {
        if (MoexMarkets.IsMoex(Account.Market))
            return await ExitQuikAsync(key, command, confirm, current).ConfigureAwait(false);

        if (!CanExecuteTrades || !Capabilities(key).HasFlag(TradingCapabilities.CancelOrders))
            return "Только чтение";

        var token = _stop.Token;
        var report = new List<string>();
        bool limits = command == BookCommand.CancelLimits;
        if (!limits)
        {
            await _protectionGate.WaitAsync(token);

            try
            {
                _rules.TryRemove(key, out _);
                _protectionStatus[key] = "";

                foreach (var id in _levels.Keys.Where(i => i.Key == key).ToArray())
                    _levels.Remove(id);
            }
            finally { _protectionGate.Release(); }
        }

        bool flatten = command == BookCommand.Flatten && Account.Market == TradingMarket.UsdtFutures;

        try
        {
            var open = await _service.FetchOpenOrdersAsync(key, token);
            var ids = open.Where(o => o.Reference.Instrument == key && !Terminal(o.State) &&
                (!limits || o.Type == OrderType.Limit && o.Reference.Category == OrderCategory.Regular))
                .Select(o => o.Reference).Distinct().ToArray();

            if (limits && (ids.Length == 0 || !confirm(string.Join(", ", ids.Select(o => o.ExchangeOrderId)))))
                return "Нет подтверждённых отмен";

            foreach (var id in ids)
            {
                if (!current())
                    return "Счёт изменился. Проверьте Orders.";

                try { await CancelOrderAsync(id, token); }
                catch (Exception) { report.Add($"Отмена {id.ExchangeOrderId} не подтверждена"); }
            }
        }
        catch (Exception) { report.Add("Не удалось сверить заявки"); }

        if (flatten && !await TakeOverHoldAsync(key, token))
        {
            report.Add("Запрошено завершение удержания. Проверьте остаток.");
        }
        else if (flatten && Hedged.HasValue)
        {
            var positions = await _service.FetchPositionsAsync(key, token);

            foreach (var position in positions.Where(p => p.Instrument == key && p.Quantity > 0))
            {
                if (!current())
                    return "Счёт изменился. Проверьте Orders.";

                var side = position.Side == PositionSide.Long ? OrderSide.Sell : OrderSide.Buy;

                try
                {
                    await CreateMarketOrderAsync(new MarketOrderRequest(key, side, position.Quantity,
                        true, Hedged.Value ? position.Side : null), token);
                }
                catch (Exception) { report.Add($"Закрытие {position.Side} не подтверждено"); }
            }
        }
        else if (command == BookCommand.Flatten)
            report.Add("Закрытие недоступно. Проверьте позицию.");

        var remaining = await _service.FetchOpenOrdersAsync(key, token);
        report.Add($"Осталось заявок: {remaining.Count(o => o.Reference.Instrument == key && !Terminal(o.State))}");

        if (!limits && Account.Market == TradingMarket.UsdtFutures)
        {
            var positions = await _service.FetchPositionsAsync(key, token);

            foreach (var position in positions.Where(p => p.Instrument == key && p.Quantity > 0))
                report.Add($"{position.Side} {position.Quantity} · Позиция без защиты, проверьте Orders");
        }

        return string.Join(" · ", report);
    }

    /// <summary>Attempts each confirmed cancellation once and reports its independent result.</summary>
    public async Task<IReadOnlyList<string>> CancelBatchAsync(CancelBatch batch, CancellationToken ct = default)
    {
        if (batch.Account != Account)
            throw new ArgumentException("Cancellation batch belongs to another account.");

        var results = new List<string>();

        foreach (var order in batch.Orders)
        {
            ct.ThrowIfCancellationRequested();

            try { results.Add($"{order.ExchangeOrderId}: {(await CancelOrderAsync(order, ct).ConfigureAwait(false)).State}"); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { results.Add($"{order.ExchangeOrderId}: {TradingErrorText.FromException(ex)}"); }
        }

        return results;
    }

    /// <summary>Recognizes final exchange statuses without depending on a provider adapter.</summary>
    public static bool Terminal(OrderState state) => state is OrderState.Filled or OrderState.Canceled or OrderState.Expired or OrderState.Rejected;

    /// <summary>Stops further actions immediately when keys or profile settings change.</summary>
    public void Suspend() => _stop.Cancel();

    /// <summary>Stops subscriptions and releases the transport without canceling any live exchange orders.</summary>
    public async ValueTask DisposeAsync()
    {
        await _tracking.WaitAsync().ConfigureAwait(false);

        try
        {
            if (_disposed)
                return;

            _disposed = true;
            await _stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(_workers).ConfigureAwait(false);
            await _service.DisposeAsync().ConfigureAwait(false);
        }
        finally { _tracking.Release(); }
    }
}
