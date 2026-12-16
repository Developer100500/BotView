using System.Collections.ObjectModel;
using BotView.Models;
using BotView.Services;

namespace BotView.ViewModels;

public sealed partial class OrderBookViewModel
{
    private TradingSessionManager? _tradingManager;
    private TradingAccountSession? _trading;
    private TradingAccountProfile? _selectedAccount;
    private readonly BotView.Configuration.QuikConnectionOptions? _quikOptions;
    private bool _terminalAccount;

    /// <summary>True while an order or leverage request is awaiting the exchange, blocking edits and a second submit.</summary>
    private bool _tradeBusy;
    private TaskCompletionSource? _pendingSubmission;
    private bool _exitQueued;
    private bool _bindingAccount;
    private string? _accountBindingError;
    private bool _postOnly;
    private int _accountGeneration;
    private int _managerRevision = -1;
    private OrderQuantityCurrency _quantityCurrency;
    private bool _mouseTrading;
    private Task _bindTask = Task.CompletedTask;

    public TradingEnvironment Environment { get; private set; }

    public string MarketLabel => IsQuik ? TradingInstrument.Board : IsFutures ? "USDT" : "Spot";
    internal IReadOnlyList<OrderSnapshot> OwnOrders => _ownOrders;

    public string EnvironmentText
    {
        get
        {
            if (IsQuik)
                return $"QUIK · {(MouseTrading ? "быстро" : _trading?.CanExecuteTrades == true ? "торговля" : "просмотр")}";

            return Environment == TradingEnvironment.Testnet ? "Testnet" : "MAINNET";
        }
    }

    public bool IsQuik => MoexMarkets.IsMoex(Market);

    public bool IsFutures => Market is TradingMarket.UsdtFutures or TradingMarket.MoexFutures;

    public InstrumentKey TradingInstrument => _listedInstrument?.Key ?? new(Exchange, IsFutures ? "futures" : "spot", "", Symbol);

    private bool _reduceOnly;
    private bool? _hedged;
    private string _positionTarget = "Long";
    public string[] PositionTargets { get; } = ["Long", "Short"];

    public bool ReduceOnly
    {
        get => _reduceOnly; set
        {
            if (IsTradeEditable)
            {
                _reduceOnly = value;
                Changed();
            }
        }
    }

    public string PositionTarget
    {
        get => _positionTarget; set
        {
            if (IsTradeEditable && PositionTargets.Contains(value))
            {
                _positionTarget = value;
                Changed();
            }
        }
    }

    /// <summary>Hedge mode chooses a leg. One-way and an unreported mode send Buy or Sell only.</summary>
    public bool ShowPositionSide => IsFutures && _hedged == true;

    public string PositionModeText => !IsFutures || _trading is null ? "" : _hedged switch
    {
        true => "Hedge mode",
        false => "One-way mode",
        _ => "Position mode unavailable"
    };

    private PositionSide? SelectedPositionSide
    {
        get
        {
            if (!ShowPositionSide)
                return null;

            return PositionTarget == "Long" ? PositionSide.Long : PositionSide.Short;
        }
    }

    public string PositionsText
    {
        get
        {
            if (!IsFutures && !IsQuik)
                return "";

            var positions = (_trading?.Current.Balance?.Positions ?? [])
                .Where(p => p.Instrument == TradingInstrument)
                .Select(p =>
                {
                    if (IsQuik)
                        {
                        var mark = p.Side == PositionSide.Long ? _update?.Snapshot?.BestBid : _update?.Snapshot?.BestAsk;
                        var valuation = mark is { } currentPrice
                            ? _trading?.ValueOf(TradingInstrument, p.Quantity, currentPrice) : null;
                        var initial = p.AveragePrice is > 0
                            ? _trading?.ValueOf(TradingInstrument, p.Quantity, p.AveragePrice.Value) : null;
                        var units = p.QuantityUnit == QuantityUnit.Lots &&
                            TradingMetadata is SecurityInstrument { LotSize: > 0 and { } lotSize }
                            ? $" ({Format(p.Quantity * lotSize)} шт.)" : "";
                        var valueText = valuation is { } value ? $" · {Format(value.Amount)} {value.Currency}" : "";
                        if (valuation is { } current && initial is { } entry && entry.Currency == current.Currency)
                        {
                            var pnl = (current.Amount - entry.Amount) * (p.Side == PositionSide.Long ? 1 : -1);
                            valueText += $" · оценка PnL {Format(pnl)} {current.Currency}";
                        }

                        return $"{p.Side}: {p.Quantity} {p.QuantityUnit}{units} · средняя {p.AveragePrice?.ToString() ?? "—"}{valueText}";
                    }

                    return $"{p.Side}: {p.Quantity} contracts · {p.Leverage}x · {p.MarginMode} · PnL {p.UnrealizedPnl?.Amount} USDT";
                });

            return string.Join(" · ", positions);
        }
    }

    private string _leverageText = "";
    public string[] LeverageOptions { get; } = ["1", "2", "3", "5", "10", "20", "25", "50", "100"];
    public RelayCommand ApplyLeverageCommand { get; private set; } = null!;

    /// <summary>Edits the requested leverage without changing the exchange until Apply is pressed.</summary>
    public string LeverageText
    {
        get => _leverageText;
        set
        {
            if (!IsTradeEditable || value == _leverageText)
            {
                return;
            }

            _leverageText = value;
            Changed();
        }
    }

    public bool CanApplyLeverage => !IsQuik && !_disposed && IsFutures && IsTradeEditable &&
        _trading?.Current.Connected == true && int.TryParse(LeverageText, out var leverage) && leverage >= 1;

    public ObservableCollection<TradingAccountProfile> Accounts { get; } = new();
    private IReadOnlyList<OrderSnapshot> _ownOrders = [];
    public OrderQuantityCurrency[] QuantityCurrencies { get; } = [OrderQuantityCurrency.Base, OrderQuantityCurrency.Quote];
    public RelayCommand ReconnectCommand { get; private set; } = null!;

    public bool CanOpenOrders => !_disposed && SelectedAccount is not null && _tradingManager is not null;

    internal string? ConnectedAccountId => _trading?.Account.AccountId;

    public bool IsTradeEditable => !_tradeBusy && !_bindingAccount;

    public bool CanSelectMouseTrading => !_disposed && IsLimitOrder && !_tradeBusy &&
        (!IsQuik || !_bindingAccount && _accountBindingError is null &&
            _trading is { CanExecuteTrades: true, Current.Connected: true });

    public bool ShowCryptoFutures => IsFutures && !IsQuik;
    public bool ShowPostOnly => !IsQuik;
    public bool ShowAccountSelector => !UsesQuikTerminal;
    private bool UsesQuikTerminal => IsQuik && _quikOptions?.ConnectionId == ConnectionId;
    public RelayCommand AuthorizeQuikCommand { get; private set; } = null!;
    public string AuthorizeQuikText => _trading?.CanExecuteTrades == true ? "Отключить торговлю" : "Разрешить торговлю QUIK";
    public string QuikConnectionText => IsQuik ? ConnectionId : "";

    /// <summary>Changes account execution permission without submitting a transaction.</summary>
    internal async Task ToggleQuikTradingAsync()
    {
        if (_trading is not { CanAuthorizeTrading: true } session)
            return;

        _tradeBusy = true;
        Changed();

        try
        {
            if (session.CanExecuteTrades)
            {
                _mouseTrading = false;
                ReleaseHold();
                session.DisarmAutomatic(TradingInstrument);
                await session.AuthorizeTradingAsync(false, _stop.Token);
            }
            else
            {
                await session.AuthorizeTradingAsync(true, _stop.Token, TradingInstrument);
                _accountBindingError = null;
                _tradeStatus = $"Счёт и класс {TradingInstrument.Board} сверены. Торговля разрешена.";
            }
        }
        catch (Exception ex) { _tradeStatus = TradingErrorText.FromException(ex); }
        finally
        {
            _tradeBusy = false;
            Changed();
        }
    }

    /// <summary>Arms quick entry only for the current book and account.</summary>
    public bool MouseTrading
    {
        get => _mouseTrading;
        set
        {
            if (!CanSelectMouseTrading || value == _mouseTrading)
            {
                return;
            }

            if (!value)
            {
                ReleaseHold();
                _trading?.DisarmAutomatic(TradingInstrument);
            }

            _mouseTrading = value;

            if (value && (_preferences.StopLoss.Enabled || _preferences.TakeProfit.Enabled))
                _trading?.ArmProtection(TradingInstrument, _preferences);

            Changed();
        }
    }

    public string AccountStatus => _bindingAccount ? "Connecting account…"
        : _accountBindingError ?? _trading?.Current.Message ?? (UsesQuikTerminal
            ? "Ожидание торговых реквизитов QUIK." : "Select an account with API keys.");

    public string AccountConnectionText
    {
        get
        {
            if (_bindingAccount)
                return "Account: connecting…";

            return _trading?.Current.Connected == true ? "Account: connected" : "Account: disconnected";
        }
    }

    public string AccountIdentity
    {
        get
        {
            if (_trading is null)
                return "";

            return _trading.Account.AccountId.StartsWith("key:", StringComparison.Ordinal)
                ? "Account verified by this API key"
                : _trading.Account.AccountId;
        }
    }

    private TradingInstrument? TradingMetadata => _trading?.GetOrderInputCalculator(TradingInstrument).Instrument;

    public string QuikValuationText
    {
        get
        {
            if (!IsQuik || TradingMetadata is not { } metadata)
                return "";

            return metadata switch
            {
                BondInstrument bond =>
                    $"Номинал {bond.FaceValue?.ToString() ?? "—"} · НКД {bond.AccruedInterest?.ToString() ?? "—"} {bond.Currency}",
                TraditionalFutureInstrument future =>
                    $"ГО Buy {future.BuyCollateral?.Amount.ToString() ?? "—"} · Sell {future.SellCollateral?.Amount.ToString() ?? "—"} {future.SettlementCurrency}",
                _ => ""
            };
        }
    }

    public string BalanceText
    {
        get
        {
            if (IsQuik)
            {
                var balances = (_trading?.Current.Balance?.Balances ?? [])
                    .Select(b => $"{b.Currency}: {b.Total} · доступно {b.Available} · заблокировано {b.Reserved}");
                var margins = (_trading?.Current.Balance?.Margins ?? [])
                    .Select(m => $"{m.Currency}: ГО {m.InitialMargin} · доступно {m.AvailableFunds} · вариационная маржа {m.VariationMargin}");

                return string.Join(" · ", balances.Concat(margins));
            }

            if (IsFutures)
            {
                var margin = _trading?.Current.Balance?.Margins?.FirstOrDefault(m => m.Currency == "USDT");

                return $"Available margin: {margin?.AvailableFunds?.ToString() ?? "?"} USDT";
            }

            if (_trading?.Current.Balance?.Balances is not { } spotBalances)
                return "Balance unavailable";

            var availableBalances = spotBalances
                .Where(b => b.Currency == Symbol.Split('/')[0] || b.Currency == Symbol.Split('/').Last().Split(':')[0])
                .Select(b => $"{b.Currency}: {b.Available?.ToString() ?? "?"} free");

            return string.Join(" · ", availableBalances);
        }
    }

    public TradingAccountProfile? SelectedAccount
    {
        get => _selectedAccount;
        set
        {
            if (UsesQuikTerminal || _tradeBusy || value?.Id == _selectedAccount?.Id)
                return;

            _selectedAccount = value;
            _bindTask = BindAccountAsync();
        }
    }

    public bool PostOnly
    {
        get => _postOnly; set
        {
            if (!IsTradeEditable)
                return;

            _postOnly = value;
            Changed();
        }
    }

    public OrderQuantityCurrency QuantityCurrency
    {
        get => _quantityCurrency;
        set
        {
            if (!CanSelectQuantityCurrency || value == _quantityCurrency || !Enum.IsDefined(value))
                return;

            try
            {
                if (_trading is not null && TryPositive(PriceText, out var price) && TryPositive(AmountText, out var input))
                {
                    var quantity = _trading.GetOrderInputCalculator(TradingInstrument).ConvertQuantity(input, price, _quantityCurrency);
                    _amountText = Format(value == OrderQuantityCurrency.Base ? quantity : _trading.GetOrderInputCalculator(TradingInstrument).OrderNotional(quantity, price));
                }
                else _amountText = "";
            }
            catch (Exception) { _amountText = ""; }

            _quantityCurrency = value;
            Changed();
        }
    }

    public string QuantityHeader
    {
        get
        {
            if (IsQuik)
                return QuantityCurrency == OrderQuantityCurrency.Quote ? "Сумма (RUB)" :
                    IsFutures ? "Количество (контракты)" : "Количество (лоты)";

            if (IsFutures && QuantityCurrency == OrderQuantityCurrency.Base)
                return "Quantity (contracts)";

            var currency = QuantityCurrency == OrderQuantityCurrency.Base
                ? Symbol.Split('/')[0]
                : Symbol.Split('/').Last().Split(':')[0];

            return $"Quantity ({currency})";
        }
    }

    private OrderType _selectedOrderType = OrderType.Limit;
    public OrderType[] OrderTypes { get; } = [OrderType.Limit, OrderType.Market];

    public bool IsLimitOrder => SelectedOrderType == OrderType.Limit;

    public bool CanSelectQuantityCurrency => IsTradeEditable && IsLimitOrder &&
        (!IsQuik || _trading?.Capabilities(TradingInstrument).HasFlag(TradingCapabilities.MonetaryQuantity) == true);

    /// <summary>Resets incompatible draft options and disables mouse trading when Market is selected.</summary>
    public OrderType SelectedOrderType
    {
        get => _selectedOrderType;
        set
        {
            if (!IsTradeEditable || !OrderTypes.Contains(value) || value == _selectedOrderType)
                return;

            ReleaseHold();
            _trading?.DisarmAutomatic(TradingInstrument);
            _selectedOrderType = value;
            _amountText = "";
            _quantityCurrency = OrderQuantityCurrency.Base;
            _postOnly = false;

            if (!IsLimitOrder)
                _mouseTrading = false;

            Changed();
        }
    }

    /// <summary>Prepares and validates only required input and exchange precision, without trading policy checks.</summary>
    private (decimal Quantity, decimal Price) PreparedInput(decimal? explicitPrice = null, bool isMarketOrder = false)
    {
        if (_trading is null)
            throw new InvalidOperationException("Select a connected account.");
        if (!TryPositive(AmountText, out var input))
            throw new ArgumentException("Enter a quantity greater than zero.");

        decimal price = 1;

        if (isMarketOrder && QuantityCurrency == OrderQuantityCurrency.Quote)
            throw new ArgumentException("Для рыночной заявки выберите количество.");

        if (!isMarketOrder && IsLimitOrder)
        {
            if (explicitPrice.HasValue)
                price = explicitPrice.Value;
            else if (!TryPositive(PriceText, out price))
                throw new ArgumentException("Enter a limit price greater than zero.");

            price = _trading.GetOrderInputCalculator(TradingInstrument).PriceToPrecision(price);

            if (price <= 0)
                throw new ArgumentException("Price rounds to zero at exchange precision.");
        }

        var quantity = _trading.GetOrderInputCalculator(TradingInstrument).ConvertQuantity(input, price,
            IsLimitOrder ? QuantityCurrency : OrderQuantityCurrency.Base);

        if (quantity <= 0)
            throw new ArgumentException("Quantity rounds to zero at exchange precision.");

        return (quantity, price);
    }

    public string TradingInputHint => ValidateOrderInput(out _);

    /// <summary>Checks the current book, account and draft for both command availability and submission.</summary>
    private string ValidateOrderInput(out (decimal Quantity, decimal Price) input, decimal? price = null, bool market = false, bool routeOnly = false)
    {
        input = default;

        if (_disposed)
            return "The order book is closed.";
        if (_tradeBusy)
            return "Waiting for the exchange response…";
        if (_bindingAccount)
            return "Connecting account…";
        if (_accountBindingError is not null)
            return _accountBindingError;
        if (_tradingManager is null || _selectedAccount is null || _trading is null)
            return UsesQuikTerminal ? "QUIK ещё не подтвердил торговый счёт."
                : IsQuik ? "Выберите торговый счёт QUIK." : "Select an account with API keys.";
        if (_managerRevision != _tradingManager.Revision)
            return "Account settings changed. Wait for the account to reconnect.";
        if (!_trading.Current.Connected)
            return "Reconnect the trading account.";
        if (!_trading.CanExecuteTrades)
            return IsQuik ? "QUIK: только чтение. Разрешите торговлю в F8." : "The selected connection is read-only.";

        var account = _trading.Account;
        var instrument = TradingInstrument;

        if (account.ConnectionId != (IsQuik ? ConnectionId : _selectedAccount.Id.ToString()) ||
            account.Venue != (IsQuik ? "MOEX" : Exchange) || account.Market != Market ||
            !IsQuik && account.Environment != Environment)
        {
            return "The connected account does not match this order book.";
        }

        if (IsQuik ? !MoexMarkets.Matches(instrument, Market) || instrument != _listedInstrument?.Key
            : instrument.Venue != Exchange || instrument.Market != (IsFutures ? "futures" : "spot") ||
              instrument.SecurityId != Symbol || string.IsNullOrWhiteSpace(instrument.SecurityId))
        {
            return "The trading instrument does not match this order book.";
        }

        if (IsFutures && _hedged is null)
            return "The exchange did not report whether this account is in one-way or hedge mode.";

        try
        {
            if (!routeOnly)
                input = PreparedInput(price, market);

            return "";
        }
        catch (ArgumentException ex) { return ex.Message; }
        catch (Exception) { return "Could not format order quantity or price."; }
    }

    public string OrderPreview
    {
        get
        {
            // Without a connected account there is nothing to preview; avoid throwing on every 50 ms refresh.
            if (_trading is null)
                return "";

            try
            {
                var input = PreparedInput();
                var unit = IsQuik ? QuantityHeader : IsFutures ? "contracts" : Symbol.Split('/')[0];

                if (IsQuik && IsLimitOrder)
                {
                    var estimate = _trading.ValueOf(TradingInstrument, input.Quantity, input.Price);
                    return $"{Format(input.Quantity)} {unit} @ {Format(input.Price)} · " +
                        (estimate is { } value ? $"{Format(value.Amount)} {value.Currency}" : "Оценка недоступна");
                }

                if (!IsLimitOrder)
                    return $"{Format(input.Quantity)} {unit} · Market; execution price is determined by the exchange";

                return $"{Format(input.Quantity)} {unit} @ {Format(input.Price)} · {Format(_trading!.GetOrderInputCalculator(TradingInstrument).OrderNotional(input.Quantity, input.Price))} {Symbol.Split('/').Last().Split(':')[0]} (excluding commission)";
            }
            catch (Exception) { return ""; }
        }
    }

    /// <summary>Shows an opening-margin estimate at the selected leverage without affecting order eligibility.</summary>
    public string MarginPreview
    {
        get
        {
            if (!IsFutures || IsQuik)
            {
                return "";
            }

            if (ReduceOnly)
            {
                return "Initial margin estimate is not applicable to Reduce-only orders.";
            }

            if (!int.TryParse(LeverageText, out var leverage) || leverage < 1)
            {
                return "Select leverage to estimate initial margin.";
            }

            try
            {
                var input = PreparedInput();
                var calculator = _trading!.GetOrderInputCalculator(TradingInstrument);
                var suffix = $" USDT at selected {leverage}x (excluding fees)";

                if (IsLimitOrder)
                {
                    var margin = calculator.EstimateInitialMargin(input.Quantity, input.Price, leverage);

                    return $"Estimated initial margin: ≈ {Format(margin)}{suffix}";
                }

                var book = _update?.Snapshot;

                if (_update?.Connection != OrderBookConnection.Live || book is null ||
                    DateTimeOffset.UtcNow - book.ReceivedAt > TimeSpan.FromSeconds(10) ||
                    book.BestAsk is not > 0 || book.BestBid is not > 0)
                {
                    return "Estimated initial margin: unavailable until live market prices arrive.";
                }

                var buy = calculator.EstimateInitialMargin(input.Quantity, book.BestAsk.Value, leverage);
                var sell = calculator.EstimateInitialMargin(input.Quantity, book.BestBid.Value, leverage);

                return $"Estimated initial margin: Buy ≈ {Format(buy)} / Sell ≈ {Format(sell)}{suffix}; based on best ask/bid, before slippage.";
            }
            catch (Exception)
            {
                return "Enter a valid quantity and price to estimate initial margin.";
            }
        }
    }

    /// <summary>Initializes trade controls without contacting any exchange or starting an order.</summary>
    private void InitializeTrading(TradingSessionManager? manager, TradingEnvironment environment)
    {
        _tradingManager = manager;
        Environment = environment;
        ApplyLeverageCommand = new RelayCommand(_ => ApplyLeverageAsync(), _ => CanApplyLeverage);
        ReconnectCommand = new RelayCommand(_ => BindAccountAsync(), _ => !_tradeBusy && !_bindingAccount &&
            (UsesQuikTerminal || SelectedAccount is not null));
        AuthorizeQuikCommand = new RelayCommand(_ => ToggleQuikTradingAsync(),
            _ => IsQuik && IsTradeEditable && _trading is { CanAuthorizeTrading: true, Current.Connected: true });
        ReloadAccounts();
    }

    /// <summary>Updates available profiles on the UI timer and rebinds after keys/profile changes.</summary>
    private void ReloadAccounts()
    {
        if (_tradingManager is null)
            return;

        _managerRevision = _tradingManager.Revision;

        try
        {
            var settings = _tradingManager.Settings();
            var oldId = _selectedAccount?.Id;
            Accounts.Clear();

            foreach (var profile in settings.Profiles.Where(p => p.Exchange == Exchange && (IsQuik || p.Environment == Environment) && p.Market == Market &&
                (!IsQuik || p.Quik is { } q && ConnectionId == $"quik:{q.Host}:{q.Port}"))) Accounts.Add(profile);

            _selectedAccount = Accounts.FirstOrDefault(p => p.Id == oldId)
                ?? Accounts.FirstOrDefault(p => p.Id == settings.ActiveProfiles.GetValueOrDefault(Exchange));
            _terminalAccount = false;
            _bindTask = BindAccountAsync(preserveTradeStatus: oldId is not null);
        }
        catch (Exception) when (UsesQuikTerminal)
        {
            _selectedAccount = null;
            _bindTask = BindAccountAsync();
        }
        catch (Exception) { _accountBindingError = "Could not load trading account profiles."; }
    }

    /// <summary>Guards late authentication results and clears order input whenever account identity changes.</summary>
    private async Task BindAccountAsync(bool preserveTradeStatus = false)
    {
        ReleaseHold();
        _trading?.DisarmAutomatic(TradingInstrument);

        if (IsQuik && !UsesQuikTerminal && _trading is { CanExecuteTrades: true, CanAuthorizeTrading: true } prior)
        {
            try { await prior.AuthorizeTradingAsync(false, CancellationToken.None); }
            catch (ObjectDisposedException) { }
        }

        _mouseTrading = false;
        var generation = ++_accountGeneration;
        var revision = _managerRevision;
        var resolveTerminal = UsesQuikTerminal && (_selectedAccount is null || _terminalAccount);
        var selected = resolveTerminal ? null : _selectedAccount;
        _selectedAccount = selected;
        _trading = null;
        _accountBindingError = null;
        _hedged = null;
        _leverageText = "";
        _ownOrders = [];
        _priceText = "";
        _amountText = "";

        if (!preserveTradeStatus)
            _tradeStatus = "";

        _bindingAccount = resolveTerminal || selected is not null;
        Changed();

        if (!_bindingAccount || _tradingManager is null)
        {
            _bindingAccount = false;

            return;
        }

        try
        {
            if (resolveTerminal)
                selected = await _tradingManager.ResolveQuikProfileAsync(_quikOptions!, Market, TradingInstrument, _stop.Token);

            if (_disposed || generation != _accountGeneration || revision != _tradingManager.Revision)
                return;

            var service = await _tradingManager.GetAsync(selected!.Id, _stop.Token);

            if (_disposed || generation != _accountGeneration || revision != _tradingManager.Revision)
                return;

            // Keep display subscriptions separate from the order-book feed.
            await Task.Run(() => service.TrackAsync(TradingInstrument, _stop.Token));

            if (!_disposed && generation == _accountGeneration && revision == _tradingManager.Revision)
            {
                _selectedAccount = selected;
                _terminalAccount = resolveTerminal;
                _trading = service;

                if (UsesQuikTerminal && service.CanAuthorizeTrading)
                    await service.PrepareQuikTradingAsync(TradingInstrument, _stop.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_disposed && generation == _accountGeneration)
                _accountBindingError = ex is TradingServiceException safe ? safe.Message
                    : UsesQuikTerminal ? "Не удалось подтвердить торговый счёт через QUIK."
                    : "Could not connect the trading account.";
        }
        finally
        {
            if (!_disposed && generation == _accountGeneration)
            {
                _hedged = _trading?.Hedged;
                _bindingAccount = false;
                Changed();
            }
        }
    }

    /// <summary>Applies the latest detached account state without accumulating Dispatcher callbacks.</summary>
    private void RefreshTrading()
    {
        if (!_tradeBusy && _tradingManager is not null && _managerRevision != _tradingManager.Revision)
            ReloadAccounts();
        if (_trading is null)
            return;

        _hedged = _trading.Hedged;

        if (IsQuik && !_trading.CanExecuteTrades && _mouseTrading)
        {
            _mouseTrading = false;
            ReleaseHold();
            _trading.DisarmAutomatic(TradingInstrument);
        }

        _ownOrders = _trading.Current.Orders.Where(o => o.Reference.Instrument == TradingInstrument).ToArray();
    }

    /// <summary>Uses the rendered row's price and side, then submits through the same path as Buy/Sell.</summary>
    public async Task ClickLevelAsync(OrderBookRow row, int clickCount = 1)
    {
        if (_disposed || !IsTradeEditable || clickCount != 1)
        {
            return;
        }

        SelectPrice(row.Price);

        if (!MouseTrading || !IsLimitOrder || row.Side == OrderBookSide.Spread)
        {
            return;
        }

        var latest = _subscription?.Current ?? _update;
        var unavailableReason = MouseTradingUnavailableReason(latest);

        if (unavailableReason is not null)
        {
            _tradeStatus = unavailableReason;
            Changed();

            return;
        }

        await TradeAsync(row.Side == OrderBookSide.Bid ? OrderSide.Buy : OrderSide.Sell);
    }

    /// <summary>Distinguishes a disconnected public subscription from missing or stale depth, independently of account health.</summary>
    private static string? MouseTradingUnavailableReason(OrderBookUpdate? update)
    {
        if (update is null)
        {
            return "Mouse trading: waiting for the first order-book update.";
        }

        if (update.Connection != OrderBookConnection.Live)
        {
            return $"Mouse trading: order-book feed is {update.Connection}. {update.Message}";
        }

        if (update.Snapshot is not { } snapshot)
        {
            return "Mouse trading: the order-book feed has not supplied a depth snapshot yet.";
        }

        var age = DateTimeOffset.UtcNow - snapshot.ReceivedAt;

        if (age > TimeSpan.FromSeconds(10))
        {
            return FormattableString.Invariant($"Mouse trading: no order-book update for {age.TotalSeconds:0.0} s (limit: 10 s). Last received at {snapshot.ReceivedAt.ToLocalTime():HH:mm:ss}.");
        }

        return null;
    }

    /// <summary>Signals the session that the current arrow gesture has ended.</summary>
    internal void ReleaseHold() => _trading?.Release(TradingInstrument);

    private InstrumentCommandSettings _preferences = new InstrumentCommandSettings();
    public string ProtectionState => _trading?.ProtectionStatus(TradingInstrument) ?? "";

    /// <summary>Updates settings used when explicitly enabling the quick trading switch.</summary>
    internal void UpdatePreferences(InstrumentCommandSettings settings)
    {
        if (MouseTrading && (_preferences.AllowLocalQuikProtection != settings.AllowLocalQuikProtection ||
            _preferences.StopLoss != settings.StopLoss || _preferences.TakeProfit != settings.TakeProfit ||
            _preferences.Trailing != settings.Trailing || _preferences.ProfitTrailing != settings.ProfitTrailing))
            _trading?.ArmProtection(TradingInstrument, settings);

        _preferences = settings.Copy();
    }

    public string DraftSummary => $"{(string.IsNullOrEmpty(AmountText) ? "—" : AmountText)} {QuantityHeader}" + (PostOnly ? " · Post" : "") +
        (ReduceOnly ? " · Reduce" : "") + (ShowPositionSide ? $" · {PositionTarget}" : "");

    /// <summary>Applies settings to the current draft, clearing the quantity for an empty preset.</summary>
    internal void ApplySlot(InstrumentCommandSettings settings)
    {
        var value = settings.GetVolume();

        if (settings.Monetary)
            _quantityCurrency = OrderQuantityCurrency.Quote;
        else
            _quantityCurrency = OrderQuantityCurrency.Base;

        if (!value.HasValue)
            _amountText = "";
        else if (settings.Monetary && !IsLimitOrder)
            _amountText = "";
        else
            _amountText = Format(value.Value);
        Changed();
    }

    /// <summary>Describes the trigger price and current working volume for the rendered row.</summary>
    internal string TriggerHint(decimal price)
    {
        var snapshot = _update?.Snapshot;
        var side = price > snapshot?.BestAsk ? "Long" : price < snapshot?.BestBid ? "Short" : "—";

        return (IsFutures || IsQuik) && MouseTrading ? $"ПКМ · {side} · {price} · {DraftSummary}" : $"{price}";
    }

    /// <summary>Validates invocation against depth and account, using confirm for a frozen list of limit orders.</summary>
    internal async Task QuickAsync(CommandInvocation invocation, Func<string, bool> confirm)
    {
        if (MouseTrading && invocation.Command == BookCommand.Flatten && _pendingSubmission is { } pending && !_exitQueued)
        {
            _exitQueued = true;
            await pending.Task;
            _exitQueued = false;
        }

        if (!MouseTrading || _tradeBusy || _disposed || invocation.ProfileId != SelectedAccount?.Id ||
            invocation.Instrument != TradingInstrument || invocation.Connection != ConnectionId)
            return;

        if (invocation.AccountId != ConnectedAccountId)
            return;

        var error = ValidateOrderInput(out _, routeOnly: true);
        var command = invocation.Command;

        if (error.Length != 0)
        {
            _tradeStatus = error;
            Changed();
            return;
        }

        if (command is BookCommand.CancelLimits or BookCommand.CancelAll or BookCommand.Flatten)
        {
            var revision = _managerRevision;
            var session = _trading!;
            _tradeBusy = true;
            Changed();

            try
            {
                _tradeStatus = await session.ExitAsync(TradingInstrument, command, confirm,
                    () => revision == _tradingManager!.Revision && _trading == session && !_disposed);
            }
            catch (Exception ex) { _tradeStatus = TradingErrorText.FromException(ex); }
            finally
            {
                _tradeBusy = false;
                Changed();
            }

            return;
        }

        var update = _subscription?.Current ?? _update;
        var unavailable = MouseTradingUnavailableReason(update);

        if (unavailable is not null)
        {
            _tradeStatus = unavailable;
            Changed();
            return;
        }

        var snapshot = update!.Snapshot!;

        if (command is BookCommand.HoldLong or BookCommand.HoldShort)
        {
            var reason = ValidateOrderInput(out var input, market: true);

            if (!_trading!.Capabilities(TradingInstrument).HasFlag(TradingCapabilities.HoldPosition) || ReduceOnly || PostOnly || reason.Length != 0)
            {
                _tradeStatus = reason.Length > 0 ? reason : "Удержание доступно на фьючерсах без Post/Reduce.";
                Changed();
                return;
            }

            var leg = command == BookCommand.HoldLong ? PositionSide.Long : PositionSide.Short;
            var entry = new MarketOrderRequest(TradingInstrument, leg == PositionSide.Long ? OrderSide.Buy : OrderSide.Sell,
                input.Quantity, false, ShowPositionSide ? leg : null);
            var owner = _trading!;
            _tradeStatus = $"Удержание {leg}";
            Changed();
            var result = await owner.HoldAsync(entry);

            if (owner == _trading && !_disposed)
            {
                _tradeStatus = result;
                Changed();
            }

            return;
        }

        if (command is BookCommand.TakeProfit or BookCommand.StopLoss)
        {
            if (!_trading!.Capabilities(TradingInstrument).HasFlag(TradingCapabilities.StopLoss) || invocation.Price is not > 0)
            {
                _tradeStatus = "Нужны фьючерсная позиция и цена под курсором";
                Changed();
                return;
            }

            var session = _trading!;
            _tradeBusy = true;
            Changed();

            try
            {
                session.ArmProtection(TradingInstrument, invocation.Settings);
                _tradeStatus = await session.ProtectAsync(TradingInstrument,
                    (SelectedPositionSide, command == BookCommand.TakeProfit, invocation.Price.Value));
            }
            catch (Exception) { _tradeStatus = "Проверьте защиту в Orders"; }
            finally
            {
                _tradeBusy = false;
                Changed();
            }

            return;
        }

        if (command is not (BookCommand.BestBuy or BookCommand.BestSell or BookCommand.MarketBuy or
            BookCommand.MarketSell or BookCommand.TriggerEntry))
            return;

        var buy = command is BookCommand.BestBuy or BookCommand.MarketBuy;
        var price = buy ? snapshot.BestBid : snapshot.BestAsk;
        var market = command is BookCommand.MarketBuy or BookCommand.MarketSell;
        decimal? trigger = null;

        if (command == BookCommand.TriggerEntry)
        {
            trigger = invocation.Price;
            price = trigger;
            buy = trigger > snapshot.BestAsk;

            if (!_trading!.Capabilities(TradingInstrument).HasFlag(TradingCapabilities.ConditionalOrders) || ReduceOnly || PostOnly || !buy && !(trigger < snapshot.BestBid))
            {
                _tradeStatus = "Стоп-вход доступен на фьючерсах вне спреда без Post/Reduce.";
                Changed();
                return;
            }
        }

        if (price is not > 0 || market && PostOnly)
        {
            _tradeStatus = "Проверьте лучшую цену и Post-only.";
            Changed();
            return;
        }

        await TradeAsync(buy ? OrderSide.Buy : OrderSide.Sell, price, market, trigger);
    }

    /// <summary>Submits side at optional price using marketOrder for immediate fills or trigger for conditional entry.</summary>
    internal async Task TradeAsync(OrderSide side, decimal? price = null, bool marketOrder = false, decimal? trigger = null)
    {
        if (_disposed || _tradeBusy)
            return;

        if (_exitQueued || _trading?.Holding(TradingInstrument) == true)
            return;

        var validationError = ValidateOrderInput(out var input, price, marketOrder);

        if (validationError.Length != 0)
        {
            _tradeStatus = validationError;
            Changed();

            return;
        }

        var session = _trading!;
        var manager = _tradingManager!;
        var profile = _selectedAccount!;
        var generation = _accountGeneration;
        var revision = _managerRevision;
        var instrument = TradingInstrument;
        var token = _stop.Token;
        var limit = IsLimitOrder && !marketOrder && trigger is null
            ? new LimitOrderRequest(instrument, side, input.Quantity, input.Price, PostOnly, ReduceOnly, SelectedPositionSide)
            : null;
        ConditionalOrderRequest? conditional = null;
        if (IsQuik && trigger is { } at)
        {
            decimal? stopLimit = null;
            if (_preferences.Stop.Execution == StopExecution.Limit)
            {
                stopLimit = _preferences.Stop.LimitPrice ??
                    (_preferences.Stop.Offset is > 0 ? at + (side == OrderSide.Buy ? 1 : -1) * _preferences.Stop.Offset : null);

                if (stopLimit is not > 0 || (side == OrderSide.Buy ? stopLimit < at : stopLimit > at))
                {
                    _tradeStatus = "Укажите лимитную цену стоп-входа в F4.";
                    Changed();
                    return;
                }
            }

            conditional = new ConditionalOrderRequest(instrument, side, input.Quantity, ConditionalPurpose.Entry, at, stopLimit);
        }
        var market = new MarketOrderRequest(instrument, side, input.Quantity, ReduceOnly,
            trigger.HasValue && ShowPositionSide ? side == OrderSide.Buy ? PositionSide.Long : PositionSide.Short : SelectedPositionSide,
            Trigger: trigger);

        _pendingSubmission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _tradeBusy = true;
        _tradeStatus = "";

        try
        {
            Changed();

            var result = await Task.Run(() =>
            {
                if (revision != manager.Revision)
                {
                    throw new TradingServiceException(new TradingError("AccountChanged",
                        "Account settings changed before submission. No order was sent."));
                }

                if (conditional is not null)
                    return session.CreateConditionalOrderAsync(conditional, token);

                return limit is not null
                    ? session.CreateLimitOrderAsync(limit, token)
                    : session.CreateMarketOrderAsync(market, token);
            }, token);

            if (!_disposed && generation == _accountGeneration)
                _tradeStatus = $"{side}: {result.State} · {result.Reference.ExchangeOrderId} {result.StatusReason}";
        }
        catch (Exception ex) when (TradingErrorText.IsOutcomeUnknown(ex))
        {
            if (!_disposed && generation == _accountGeneration)
            {
                var order = limit is null ? $"Market {Format(input.Quantity)}" : $"Limit {Format(input.Quantity)} @ {Format(input.Price)}";
                var network = profile.Environment == TradingEnvironment.Testnet ? "Testnet" : "Mainnet";
                _tradeStatus = $"{side} {order} · {instrument.SecurityId} · {profile.Name} ({profile.Exchange}, {network}): " +
                    "order outcome is unknown. Check Orders and Executions for this account, or check the exchange directly, before trying again.";
            }
        }
        catch (Exception ex)
        {
            if (!_disposed && generation == _accountGeneration)
            {
                _tradeStatus = TradingErrorText.FromException(ex);
            }
        }
        finally
        {
            _pendingSubmission?.TrySetResult();
            _pendingSubmission = null;
            _tradeBusy = false;

            if (!_disposed)
            {
                Changed();
            }
        }
    }

    /// <summary>Applies leverage once and releases the form after success, rejection or transport failure.</summary>
    internal async Task ApplyLeverageAsync()
    {
        if (!CanApplyLeverage || _trading is null || !int.TryParse(LeverageText, out var leverage))
        {
            return;
        }

        var session = _trading;
        var generation = _accountGeneration;
        _tradeBusy = true;
        Changed();

        try
        {
            await Task.Run(() => session.SetLeverageAsync(TradingInstrument, leverage, _stop.Token));

            if (!_disposed && generation == _accountGeneration)
            {
                _tradeStatus = $"Leverage set to {leverage}x for {Symbol}.";
            }
        }
        catch (OperationCanceledException)
        {
            if (!_disposed && generation == _accountGeneration)
            {
                _tradeStatus = "Leverage response not received; check the exchange setting before trying again.";
            }
        }
        catch (Exception ex)
        {
            if (!_disposed && generation == _accountGeneration)
            {
                _tradeStatus = TradingErrorText.FromException(ex);
            }
        }
        finally
        {
            _tradeBusy = false;

            if (!_disposed)
            {
                Changed();
            }
        }
    }

}
