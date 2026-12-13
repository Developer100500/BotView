using BotView.Configuration;
using System.Threading.Channels;
using System.Globalization;
using QuikSharp.DataStructures;
using QuikSharp.DataStructures.Transaction;

namespace BotView.Services.Integrations.Quik;

/// <summary>Provides QUIK terminal reads and explicitly enabled account transactions.</summary>
public sealed partial class QuikTradingService : ITradingService, IQuikOrderBookSource
{
    private readonly TradingAccountProfile? _profile;
    private readonly TradingAccountContext? _account;
    private readonly IQuikAccountReader? _accountReader;
    private readonly IQuikTransactionClient? _transactions;
    private int _disposed;
    private int _tradePermission;
    private int _connectionState;

    public bool BrokerConnected => Volatile.Read(ref _connectionState) == 2;

    public string ConnectionStatus => Volatile.Read(ref _connectionState) switch
    {
        2 => "Lua-мост и брокер подключены",
        1 => "Lua-мост отвечает · брокер отключён",
        _ => "Нет подтверждённой связи с Lua-мостом"
    };
    private readonly Dictionary<TradingStream, Channel<bool>> _signals = Enum.GetValues<TradingStream>().ToDictionary(s => s,
        _ => Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest }));

    public TradingAccountContext Account => _account ?? throw new InvalidOperationException("A QUIK account profile is required.");

    public bool CanExecuteTrades => _transactions is not null && Volatile.Read(ref _tradePermission) != 0;

    public bool CanAuthorizeTrading => _transactions is not null;

    /// <summary>Changes trading permission after verifying the exact initial listing and account when enabling it.</summary>
    internal async Task AuthorizeAsync(bool enabled, CancellationToken ct, InstrumentKey? listing = null)
    {
        if (!enabled)
        {
            Interlocked.Exchange(ref _tradePermission, 0);
            return;
        }

        if (_transactions is null)
            throw new NotSupportedException("Подключение QUIK открыто для просмотра.");

        await VerifyExecutionRouteAsync(listing, ct).ConfigureAwait(false);
        if (listing is { } key)
        {
            await FetchInstrumentAsync(key, ct).ConfigureAwait(false);
            await ReadOrdersAsync(key, ct).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Interlocked.Exchange(ref _tradePermission, 1);
    }

    /// <summary>Reports supported operations for the exact QUIK listing.</summary>
    public TradingCapabilities GetCapabilities(InstrumentKey instrument)
    {
        ValidateInstrument(instrument);

        var capabilities = TradingCapabilities.Limit | TradingCapabilities.CancelOrders |
            TradingCapabilities.ConditionalOrders | TradingCapabilities.ClosePosition |
            TradingCapabilities.StopLoss | TradingCapabilities.TakeProfit | TradingCapabilities.ServerProtection |
            TradingCapabilities.LocalProtection | TradingCapabilities.TrailingStop | TradingCapabilities.TrailingTakeProfit;

        if (instrument.Market != "bonds")
            capabilities |= TradingCapabilities.ShortSelling;

        capabilities |= TradingCapabilities.Market | TradingCapabilities.HoldPosition;

        if (_instruments.TryGetValue(instrument, out var metadata) &&
            TradingValueCalculator.Calculate(metadata, 1, 100) is not null)
            capabilities |= TradingCapabilities.MonetaryQuantity;

        return capabilities;
    }

    /// <summary>Reconciles terminal orders before listing uncertain writes for the active account and instrument.</summary>
    internal async Task<QuikTransactionJournal.Entry[]> UnresolvedAsync(InstrumentKey key, CancellationToken ct)
    {
        ValidateInstrument(key);
        await ReadOrdersAsync(key, ct).ConfigureAwait(false);

        return QuikTransactionJournal.Default.Unresolved(Account, key);
    }

    /// <summary>Marks the specific unresolved identifiers verified by the user for this listing.</summary>
    internal async Task ResolveManuallyAsync(InstrumentKey key, IReadOnlySet<Guid> verified, CancellationToken ct)
    {
        ValidateInstrument(key);
        await ReadOrdersAsync(key, ct).ConfigureAwait(false);
        QuikTransactionJournal.Default.ResolveManually(Account, key, verified);
    }

    /// <summary>Connects to a terminal for market data and accountDetail discovery before an account is selected.</summary>
    public QuikTradingService(QuikConnectionOptions options)
    {
        _lease = QuikConnectionPool.Acquire(options);
        _timeout = TimeSpan.FromSeconds(options.RequestTimeoutSeconds);
    }

    /// <summary>Binds a profile to a terminal; execution still requires an explicit opt-in.</summary>
    public QuikTradingService(TradingAccountProfile profile, bool enableTrading = false, bool allowAuthorization = false)
        : this(profile, ProfileConnection(profile), enableTrading, allowAuthorization) { }

    /// <summary>Uses the same validated endpoint for account reads and transactions.</summary>
    private QuikTradingService(TradingAccountProfile profile, QuikConnectionOptions options, bool enableTrading, bool allowAuthorization)
        : this(options)
    {
        _profile = profile;
        _account = Context(profile);

        if (enableTrading || allowAuthorization)
            _transactions = new QuikTransactionClient(options);

        _tradePermission = enableTrading ? 1 : 0;
    }

    /// <summary>Injects account reads and an optional transaction transport for offline tests.</summary>
    internal QuikTradingService(TradingAccountProfile profile, IQuikAccountReader accountReader,
        IQuikTransactionClient? transactions = null)
    {
        ValidateProfile(profile);
        _profile = profile;
        _account = Context(profile);
        _accountReader = accountReader;
        _transactions = transactions;
        _tradePermission = transactions is null ? 0 : 1;
        _accountReader.AccountChanged += OnAccountChanged;
    }

    /// <summary>Validates the account accountDetail before acquiring a lease for the configured endpoint.</summary>
    private static QuikConnectionOptions ProfileConnection(TradingAccountProfile profile)
    {
        ValidateProfile(profile);

        return new QuikConnectionOptions { Host = profile.Quik!.Host, Port = profile.Quik.Port };
    }

    /// <summary>Restricts account sessions to QUIK shares and futures profiles.</summary>
    private static void ValidateProfile(TradingAccountProfile profile)
    {
        if (profile.Exchange != "quik" || profile.Quik is null ||
            !MoexMarkets.IsMoex(profile.Market))
        {
            throw new ArgumentException("A QUIK shares/futures profile is required.", nameof(profile));
        }
    }

    /// <summary>Requires a selected account before reading its tables or routing an order.</summary>
    private TradingAccountProfile RequireProfile() =>
        _profile ?? throw new InvalidOperationException("A QUIK account profile is required.");

    /// <summary>Loads listing metadata for the terminal or the bound account market.</summary>
    public async Task<TradingInstrument> FetchInstrumentAsync(InstrumentKey instrument, CancellationToken ct = default)
    {
        if (_profile is not null)
            ValidateInstrument(instrument);

        return await ReadInstrumentAsync(instrument, ct).ConfigureAwait(false);
    }

    /// <summary>Formats native quantities as whole lots or contracts, without sending a request.</summary>
    public decimal AmountToPrecision(InstrumentKey instrument, decimal quantity) => decimal.Floor(quantity);

    /// <summary>Formats a preview price using known instrument metadata only.</summary>
    public decimal PriceToPrecision(InstrumentKey instrument, decimal price)
    {
        var step = _instruments[instrument].PriceStep!.Value;

        return decimal.Floor(price / step) * step;
    }

    /// <summary>Returns all open regular and conditional orders belonging to the bound account.</summary>
    public async Task<IReadOnlyList<OrderSnapshot>> FetchOpenOrdersAsync(InstrumentKey instrument, CancellationToken ct = default)
    {
        ValidateInstrument(instrument);

        return (await ReadOrdersAsync(instrument, ct).ConfigureAwait(false)).Where(o => !TradingAccountSession.Terminal(o.State)).ToArray();
    }

    /// <summary>Looks up an order using both its category and exchange identifier.</summary>
    public async Task<OrderSnapshot> FetchOrderAsync(OrderReference order, CancellationToken ct = default)
    {
        ValidateInstrument(order.Instrument);

        return (await ReadOrdersAsync(order.Instrument, ct).ConfigureAwait(false)).Single(o => o.Reference == order);
    }

    /// <summary>Rejects listing/account market mismatches before exposing terminal data.</summary>
    private void ValidateInstrument(InstrumentKey instrument)
    {
        if (!MoexMarkets.Matches(instrument, RequireProfile().Market))
            throw new ArgumentException("The listing does not belong to this account market.");
    }

    /// <summary>MOEX positions are net; the adapter never changes an account's position mode.</summary>
    public Task<bool?> FetchPositionModeAsync(InstrumentKey instrument, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ValidateInstrument(instrument);

        return Task.FromResult<bool?>(false);
    }

    /// <summary>The shared session performs read-only snapshot reconciliation on its polling interval.</summary>
    public bool SupportsStream(TradingStream stream) => true;

    /// <summary>Coalesces callbacks without accumulating work during volatile markets.</summary>
    private void OnAccountChanged(TradingStream stream) => _signals[stream].Writer.TryWrite(true);

    /// <summary>Uses callbacks for fast refreshes and a heartbeat to detect broker disconnects.</summary>
    private async Task WaitForUpdateAsync(TradingStream stream, CancellationToken ct)
    {
        RequireProfile();
        using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(ct);
        heartbeat.CancelAfter(TimeSpan.FromSeconds(2));

        try { await _signals[stream].Reader.ReadAsync(heartbeat.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }

        ct.ThrowIfCancellationRequested();

        if (!await ConnectedAsync(ct).ConfigureAwait(false))
            throw new InvalidOperationException("QUIK не подключён к брокеру.");
    }

    /// <summary>Sends one limit transaction in native lots/contracts and waits for its exchange acknowledgement.</summary>
    public async Task<OrderSnapshot> CreateLimitOrderAsync(LimitOrderRequest request, CancellationToken ct = default)
    {
        var transactions = RequireTrading(ct);
        ValidateOrder(request.Instrument, request.Side, request.Quantity, request.PostOnly, request.ReduceOnly, request.PositionSide, request.Hedged);
        var instrument = await FetchInstrumentAsync(request.Instrument, ct).ConfigureAwait(false);

        if (request.Price <= 0 && !instrument.AllowNonPositivePrices)
            throw new ArgumentException("A positive limit price is required.");

        var price = PriceToPrecision(request.Instrument, request.Price);

        if (price <= 0 && !instrument.AllowNonPositivePrices)
            throw new ArgumentException("Price rounds to zero.");

        return await CreateOrderAsync(transactions, request.Instrument, request.Side, request.Quantity, price, OrderType.Limit, ct).ConfigureAwait(false);
    }

    /// <summary>Uses zero for stock market orders and the terminal's direction-specific price bound on FORTS.</summary>
    public async Task<OrderSnapshot> CreateMarketOrderAsync(MarketOrderRequest request, CancellationToken ct = default)
    {
        if (request.Trigger.HasValue || request.TakeProfit)
            throw new NotSupportedException("Используйте отдельную команду условной заявки QUIK.");

        var transactions = RequireTrading(ct);
        ValidateOrder(request.Instrument, request.Side, request.Quantity, false, request.ReduceOnly, request.PositionSide, request.Hedged);
        await FetchInstrumentAsync(request.Instrument, ct).ConfigureAwait(false);
        var price = Account.Market == TradingMarket.MoexFutures
            ? await transactions.MarketPriceAsync(request.Instrument, request.Side, ct).ConfigureAwait(false)
            : 0m;

        return await CreateOrderAsync(transactions, request.Instrument, request.Side, request.Quantity, price, OrderType.Market, ct, request.CloseNetPosition).ConfigureAwait(false);
    }

    /// <summary>Verifies account ownership and cancels a regular or conditional order once without inventing final state.</summary>
    public async Task<OrderSnapshot> CancelOrderAsync(OrderReference order, CancellationToken ct = default)
    {
        var transactions = RequireTrading(ct);
        ValidateInstrument(order.Instrument);

        if (!Enum.IsDefined(order.Category) || !long.TryParse(order.ExchangeOrderId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            throw new ArgumentException("A valid native order reference is required.");

        var existing = await FetchOrderAsync(order, ct).ConfigureAwait(false);

        if (TradingAccountSession.Terminal(existing.State))
            throw new InvalidOperationException("The order is already terminal.");

        var transaction = CreateTransaction(order.Instrument);
        transaction.ACTION = order.Category == OrderCategory.Conditional ? TransactionAction.KILL_STOP_ORDER : TransactionAction.KILL_ORDER;

        if (order.Category == OrderCategory.Conditional)
            transaction.STOP_ORDER_KEY = order.ExchangeOrderId;
        else transaction.ORDER_KEY = order.ExchangeOrderId;

        await EnsureAccountAsync(ct, order.Instrument).ConfigureAwait(false);
        var reply = await SendOnceAsync(transactions, order.Instrument, transaction, ct).ConfigureAwait(false);

        ValidateReply(reply);

        return existing with { StatusReason = "Cancellation acknowledged; final order state awaits terminal data." };
    }

    /// <summary>QUIK has no per-instrument leverage setter; broker limits and FORTS collateral are not leverage settings.</summary>
    public Task SetLeverageAsync(InstrumentKey instrument, int leverage, CancellationToken ct = default)
    {
        RequireTrading(ct);
        ValidateInstrument(instrument);

        if (leverage < 1)
            throw new ArgumentOutOfRangeException(nameof(leverage));

        throw new NotSupportedException("QUIK does not support setting per-instrument leverage.");
    }

    /// <summary>Requires explicit execution permission before forwarding a command.</summary>
    private IQuikTransactionClient RequireTrading(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        return CanExecuteTrades ? _transactions! : throw new NotSupportedException("Торговля QUIK не разрешена для этого подключения.");
    }

    /// <summary>Rejects invalid native units and unsupported guarantees before any transaction is sent.</summary>
    private void ValidateOrder(InstrumentKey instrument, OrderSide side, decimal quantity, bool postOnly, bool reduceOnly, PositionSide? positionSide, bool? hedged)
    {
        ValidateInstrument(instrument);

        if (!Enum.IsDefined(side) || quantity < 1 || decimal.Floor(quantity) != quantity || quantity > int.MaxValue)
            throw new ArgumentException("A valid direction and positive whole lots/contracts are required.");

        if (postOnly || reduceOnly || positionSide is not null || hedged == true)
            throw new NotSupportedException("QUIK net orders do not support Post-only, Reduce-only or hedge-side guarantees.");
    }

    /// <summary>Keeps the selected firm, client, account and listing explicit in every native command.</summary>
    private Transaction CreateTransaction(InstrumentKey instrument)
    {
        var accountDetail = RequireProfile().Quik!;

        if (string.IsNullOrWhiteSpace(accountDetail.FirmId) || string.IsNullOrWhiteSpace(accountDetail.TradeAccount))
            throw new ArgumentException("A firm and trading account are required.");

        return new Transaction
        {
            FIRM_ID = accountDetail.FirmId,
            ACCOUNT = accountDetail.TradeAccount,
            CLIENT_CODE = accountDetail.ClientCode,
            CLASSCODE = instrument.Board,
            SECCODE = instrument.SecurityId
        };
    }

    /// <summary>Checks broker connectivity, the selected account and the exact listing's permitted class without sending a transaction.</summary>
    private async Task VerifyExecutionRouteAsync(InstrumentKey? key, CancellationToken ct)
    {
        if (key is not null)
            ValidateInstrument(key);

        if (!await ConnectedAsync(ct).ConfigureAwait(false))
            throw new InvalidOperationException(ConnectionStatus);

        await FetchBalanceAsync(ct).ConfigureAwait(false);

        if (key is null || _accountReader is not null)
            return;

        var client = await ClientAsync(ct).ConfigureAwait(false);
        var route = RequireProfile().Quik!;
        var accounts = await client.Class.GetTradeAccounts().WaitAsync(_timeout, ct).ConfigureAwait(false);
        if (!accounts.Any(a => a.Firmid == route.FirmId && a.TrdaccId == route.TradeAccount &&
            MoexMarkets.HasBoard(a.ClassCodes, key.Board)))
            throw new InvalidOperationException($"Торговый счёт не обслуживает класс {key.Board}.");
    }

    /// <summary>Rechecks the account and listing before every write and verifies that permission is still active.</summary>
    private async Task EnsureAccountAsync(CancellationToken ct, InstrumentKey key)
    {
        await VerifyExecutionRouteAsync(key, ct).ConfigureAwait(false);
        RequireTrading(ct);
    }

    /// <summary>Preserves one dispatch and reports only a real native order identity as a pending acknowledgement.</summary>
    private async Task<OrderSnapshot> CreateOrderAsync(IQuikTransactionClient transactions, InstrumentKey instrument, OrderSide side,
        decimal quantity, decimal price, OrderType type, CancellationToken ct, bool closeNet = false)
    {
        var transaction = CreateTransaction(instrument);
        transaction.ACTION = TransactionAction.NEW_ORDER;
        transaction.TYPE = type == OrderType.Limit ? TransactionType.L : TransactionType.M;
        transaction.OPERATION = side == OrderSide.Buy ? TransactionOperation.B : TransactionOperation.S;
        transaction.QUANTITY = (int)quantity;
        transaction.PRICE = price;
        transaction.EXECUTION_CONDITION = ExecutionCondition.PUT_IN_QUEUE;

        await EnsureAccountAsync(ct, instrument).ConfigureAwait(false);
        await ValidateExecutionAsync(instrument, side, quantity, type == OrderType.Limit ? price : null, closeNet, ct).ConfigureAwait(false);
        var reply = await SendOnceAsync(transactions, instrument, transaction, ct).ConfigureAwait(false);

        ValidateReply(reply);

        var number = OrderId(reply.OrderNum.GetValueOrDefault())
            ?? await FindOrderNumberAsync(instrument, reply.TransID, OrderCategory.Regular, ct).ConfigureAwait(false)
            ?? throw new TradingServiceException(new TradingError("OutcomeUnknown", "QUIK подтвердил транзакцию без номера заявки. Проверьте F6."));

        return new OrderSnapshot(new OrderReference(instrument, number),
            reply.TransID.ToString(CultureInfo.InvariantCulture), side, type, OrderState.Pending,
            quantity, null, null, type == OrderType.Limit ? price : null, null, null, DateTimeOffset.UtcNow);
    }

    /// <summary>Looks for a native order with this transaction ID when an accepted reply omitted its order number.</summary>
    private async Task<string?> FindOrderNumberAsync(InstrumentKey key, int transactionId, OrderCategory category, CancellationToken ct)
    {
        if (_accountReader is not null || transactionId <= 0)
            return null;

        var id = OrderId(transactionId);
        for (int attempt = 0; attempt < 4; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
            var active = await ReadOrdersAsync(key, ct).ConfigureAwait(false);
            var order = active.FirstOrDefault(o => o.Reference.Category == category && o.ClientOrderId == id);
            if (order is not null)
                return order.Reference.ExchangeOrderId;
        }

        return null;
    }

    /// <summary>Persists production transaction identity before one dispatch and reconciles prior attempts from the terminal.</summary>
    private async Task<TransactionReply> SendOnceAsync(IQuikTransactionClient client, InstrumentKey key,
        Transaction transaction, CancellationToken ct)
    {
        if (_accountReader is not null)
            return await client.SendAsync(transaction, ct).ConfigureAwait(false);

        await ReadOrdersAsync(key, ct).ConfigureAwait(false);
        if (!await ConnectedAsync(ct).ConfigureAwait(false))
            throw new InvalidOperationException(ConnectionStatus);

        var journal = QuikTransactionJournal.Default;
        RequireTrading(ct);
        var id = journal.Begin(Account, key, transaction);
        TransactionReply? reply = null;
        try
        {
            RequireTrading(ct);
            reply = await client.SendAsync(transaction, ct).ConfigureAwait(false);

            return reply;
        }
        catch (TradingServiceException ex) when (ex.Error.Code == "TransactionRejected")
        {
            reply = new TransactionReply { TransID = (int)transaction.TRANS_ID.GetValueOrDefault(), Status = 4 };
            throw;
        }
        finally { journal.Update(id, transaction.TRANS_ID, reply); }
    }

    /// <summary>Distinguishes exchange rejection from timeout without exposing native response text.</summary>
    private static void ValidateReply(TransactionReply reply)
    {
        if (!QuikTransactionStatus.Accepted(reply.Status))
            throw new TradingServiceException(QuikTransactionStatus.Error(reply));
    }

    /// <summary>Polling is used instead of a synthetic private order stream.</summary>
    public async Task<IReadOnlyList<OrderSnapshot>> WatchOrdersAsync(InstrumentKey instrument, CancellationToken ct = default)
    {
        ValidateInstrument(instrument);
        await WaitForUpdateAsync(TradingStream.Orders, ct).ConfigureAwait(false);

        return await ReadOrdersAsync(instrument, ct).ConfigureAwait(false);
    }

    /// <summary>Polling is used instead of a synthetic private execution stream.</summary>
    public async Task<IReadOnlyList<ExecutionSnapshot>> WatchMyTradesAsync(InstrumentKey instrument, CancellationToken ct = default)
    {
        await WaitForUpdateAsync(TradingStream.MyTrades, ct).ConfigureAwait(false);

        return await FetchMyTradesAsync(instrument, ct).ConfigureAwait(false);
    }

    /// <summary>Polling is used instead of a synthetic private balance stream.</summary>
    public async Task<AccountSnapshot> WatchBalanceAsync(CancellationToken ct = default)
    {
        await WaitForUpdateAsync(TradingStream.Balance, ct).ConfigureAwait(false);

        return await FetchBalanceAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Releases owned subscriptions and transports while other terminal consumers keep their leases.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_accountReader is not null)
            _accountReader.AccountChanged -= OnAccountChanged;

        try
        {
            if (_transactions is not null)
                await _transactions.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (_accountReader is not null)
                await _accountReader.DisposeAsync().ConfigureAwait(false);
            else
                await DisposeTerminalAsync().ConfigureAwait(false);
        }
    }
}
