using System.ComponentModel;

namespace BotView.ViewModels;

/// <summary>Shows snapshots for one selected trading profile with independent section status.</summary>
internal sealed class AccountOverviewViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly TradingSessionManager _manager;
    private CancellationTokenSource? _refresh;
    private TradingAccountProfile? _selectedProfile;
    private int _revision;
    private bool _changingProfiles;
    private bool _disposed;

    public IReadOnlyList<TradingAccountProfile> Profiles { get; private set; } = [];
    public IReadOnlyList<AccountBalance> Balances { get; private set; } = [];
    public IReadOnlyList<MarginSnapshot> Margins { get; private set; } = [];
    public IReadOnlyList<PositionSnapshot> Positions { get; private set; } = [];
    public IReadOnlyList<OrderSnapshot> Orders { get; private set; } = [];
    public bool HasBalances => Balances.Count > 0;
    public bool HasMargins => Margins.Count > 0;
    public string Status { get; private set; } = "";
    public string BalanceStatus { get; private set; } = "";
    public string PositionsStatus { get; private set; } = "";
    public string OrdersStatus { get; private set; } = "";
    public RelayCommand RefreshCommand { get; }
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Prefers the active account for the source currently selected in the workspace.</summary>
    public AccountOverviewViewModel(TradingSessionManager manager, string exchange)
    {
        _manager = manager;
        RefreshCommand = new RelayCommand(_ => RefreshAsync(), _ => !_disposed && _refresh is null);
        LoadProfiles(exchange);
    }

    /// <summary>Clears the previous account's values immediately and loads the newly selected account.</summary>
    public TradingAccountProfile? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (_disposed || _changingProfiles || _selectedProfile == value)
                return;

            var previous = _refresh;
            _refresh = null;
            previous?.Cancel();
            _selectedProfile = value;
            ClearSnapshot();
            if (value is null)
                Status = "Выберите торговый профиль.";
            Changed();
            _ = RefreshAsync();
        }
    }

    /// <summary>Reloads profile metadata and retains only a selection that still exists.</summary>
    private void LoadProfiles(string? exchange = null)
    {
        _changingProfiles = true;
        _revision = _manager.Revision;
        ClearSnapshot();

        try
        {
            var settings = _manager.OverviewSettings();
            Profiles = settings.Profiles;

            if (exchange is not null)
            {
                var active = settings.ActiveProfiles.GetValueOrDefault(exchange);
                _selectedProfile = Profiles.FirstOrDefault(p => p.Exchange == exchange && p.Id == active)
                    ?? Profiles.FirstOrDefault(p => p.Exchange == exchange)
                    ?? Profiles.FirstOrDefault();
            }
            else
            {
                _selectedProfile = Profiles.FirstOrDefault(p => p.Id == _selectedProfile?.Id);
            }

            Status = Profiles.Count == 0 ? "Добавьте торговый профиль в настройках счетов."
                : _selectedProfile is null ? "Выберите торговый профиль." : "";
        }
        catch (Exception ex)
        {
            Profiles = [];
            _selectedProfile = null;
            Status = TradingErrorText.FromException(ex);
        }
        finally
        {
            Changed();
            _changingProfiles = false;
        }
    }

    /// <summary>Polls without overlapping reads or applying results after an account switch.</summary>
    public async Task RefreshAsync()
    {
        if (_disposed || _refresh is not null)
            return;

        if (_revision != _manager.Revision)
            LoadProfiles();

        if (SelectedProfile is not { } profile)
            return;

        using var request = new CancellationTokenSource();
        _refresh = request;
        if (Status.Length == 0)
            Status = "Загрузка данных счёта…";
        Changed();

        try
        {
            var session = await _manager.GetAsync(profile.Id, request.Token);
            var snapshot = await session.ReadOverviewAsync(request.Token);
            if (ReferenceEquals(_refresh, request) && _revision == _manager.Revision)
                Apply(snapshot);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(_refresh, request) && _revision == _manager.Revision)
                Status = "Данные не обновились. " + TradingErrorText.FromException(ex);
        }
        finally
        {
            if (ReferenceEquals(_refresh, request))
            {
                _refresh = null;
                Changed();
            }
        }
    }

    /// <summary>Keeps the previous rows on section failures and labels those rows as stale.</summary>
    private void Apply(AccountOverviewSnapshot snapshot)
    {
        if (snapshot.Balance.Data is { } account)
        {
            Balances = account.Balances ?? [];
            Margins = account.Margins ?? [];
        }

        if (snapshot.Positions.Data is { } positions)
            Positions = positions.OrderBy(position => position.Instrument.SecurityId).ThenBy(position => position.Side).ToArray();

        if (snapshot.Orders.Data is { } orders)
            Orders = orders.OrderBy(order => order.Reference.Instrument.SecurityId)
                .ThenByDescending(order => order.CreatedAt).ToArray();

        BalanceStatus = SectionStatus(snapshot.Balance.Error, Balances.Count + Margins.Count, "Нет данных о денежных остатках.");
        var emptyPositions = SelectedProfile?.Market == TradingMarket.CryptoSpot
            ? "Спотовые активы отображаются во вкладке «Баланс»."
            : "Открытых позиций нет.";
        PositionsStatus = SectionStatus(snapshot.Positions.Error, Positions.Count, emptyPositions);
        OrdersStatus = SectionStatus(snapshot.Orders.Error, Orders.Count, "Активных заявок нет.");
        Status = snapshot.Balance.Data is null && snapshot.Positions.Data is null && snapshot.Orders.Data is null
            ? "Данные счёта не обновились."
            : $"Последнее обновление {DateTime.Now:HH:mm:ss}";
    }

    /// <summary>Distinguishes an empty account section from a request failure.</summary>
    private static string SectionStatus(string? error, int rows, string emptyText)
    {
        if (error is not null)
            return rows > 0 ? "Показаны данные предыдущего обновления. " + error : error;

        return rows == 0 ? emptyText : "";
    }

    /// <summary>Removes all values associated with the previous profile.</summary>
    private void ClearSnapshot()
    {
        Balances = [];
        Margins = [];
        Positions = [];
        Orders = [];
        Status = BalanceStatus = PositionsStatus = OrdersStatus = "";
    }

    /// <summary>Publishes the current selection, rows and refresh availability.</summary>
    private void Changed()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        RefreshCommand.RaiseCanExecuteChanged();
    }

    /// <summary>Stops pending reads without changing the shared session or its orders.</summary>
    public void Dispose()
    {
        _disposed = true;
        var refresh = _refresh;
        _refresh = null;
        refresh?.Cancel();
    }
}
