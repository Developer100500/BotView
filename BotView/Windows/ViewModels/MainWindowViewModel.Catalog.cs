using BotView.Configuration;
using BotView.Models;

namespace BotView.ViewModels;

public sealed partial class MainWindowViewModel
{
    private IReadOnlyList<TradingInstrument> _catalogInstruments = [];
    private IReadOnlyList<InstrumentCatalogRow> _catalogRows = [];
    private const string DefaultCatalogCategory = "Shares";
    private string _selectedCatalogCategory = DefaultCatalogCategory;
    private string _catalogErrorText = "";
    private bool _isCatalogLoading;

    private (TradingInstrument Instrument, QuikConnectionOptions Options)? _quikChart;
    private string _quikChartStatus = "";

    public string QuikChartStatus
    {
        get => _quikChartStatus;
        private set
        {
            _quikChartStatus = value;
            OnPropertyChanged();
        }
    }

    internal (TradingInstrument Instrument, QuikConnectionOptions Options)? QuikChart =>
        SelectedExchange == "quik" ? _quikChart : null;

    public bool HasQuikChart => QuikChart.HasValue;

    public bool IsInstrumentCatalogMode => SelectedExchange == "quik" ? !HasQuikChart :
        _exchangeDefinitions.FirstOrDefault(d => d.Id == SelectedExchange)?.SupportedTimeframes.Count == 0;

    public bool IsChartMode => !IsInstrumentCatalogMode;

    public string SearchPlaceholder => IsInstrumentCatalogMode ? "Search by ticker, ISIN or name" : "Search for a pair, e.g. BTC/USDT";

    public bool IsBlockingBusy => IsBusy && IsChartMode;

    public IReadOnlyList<string> CatalogCategories { get; } = [DefaultCatalogCategory, "Bonds", "Futures"];
    public RelayCommand RefreshCatalogCommand { get; }

    public IReadOnlyList<InstrumentCatalogRow> CatalogRows => _catalogRows;

    public string CatalogCountText => $"Found: {_catalogRows.Count} of {_catalogInstruments.Count}";

    public string CatalogErrorText
    {
        get => _catalogErrorText;
        private set
        {
            _catalogErrorText = value;
            OnPropertyChanged();
        }
    }

    public bool IsCatalogLoading
    {
        get => _isCatalogLoading;
        private set
        {
            _isCatalogLoading = value;
            OnPropertyChanged();
            RefreshCatalogCommand.RaiseCanExecuteChanged();
        }
    }

    public string SelectedCatalogCategory
    {
        get => _selectedCatalogCategory;
        set
        {
            if (_selectedCatalogCategory == value || !CatalogCategories.Contains(value))
                return;

            _selectedCatalogCategory = value;
            OnPropertyChanged();
            FilterCatalog();
        }
    }

    public Task RefreshCatalogAsync() => IsInstrumentCatalogMode && !IsCatalogLoading
        ? StartSelectionLoadAsync() : Task.CompletedTask;

    private void ResetCatalog()
    {
        _quikChart = null;
        OnPropertyChanged(nameof(HasQuikChart));
        _catalogInstruments = [];
        _catalogRows = [];
        _selectedCatalogCategory = DefaultCatalogCategory;
        CatalogErrorText = "";
        IsCatalogLoading = false;
        OnPropertyChanged(nameof(SelectedCatalogCategory));
        OnPropertyChanged(nameof(CatalogRows));
        OnPropertyChanged(nameof(CatalogCountText));
    }

    private void FilterCatalog()
    {
        var query = SearchText.Trim();
        _catalogRows = _catalogInstruments.Select(i => new InstrumentCatalogRow(i))
            .Where(row => row.Type == SelectedCatalogCategory &&
                (query.Length == 0 || row.Ticker.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 row.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 row.Instrument.Isin?.Contains(query, StringComparison.OrdinalIgnoreCase) == true))
            .OrderByDescending(row => row.DailyTurnover)
            .ToArray();
        OnPropertyChanged(nameof(CatalogRows));
        OnPropertyChanged(nameof(CatalogCountText));
    }

    private async Task LoadCatalogAsync(string exchange, CancellationTokenSource source)
    {
        IsCatalogLoading = true;
        CatalogErrorText = "";
        var route = exchange;
        if (exchange == "quik" && Timeframes.Count > 0)
            route = QuikConnection().ConnectionId;
        var instruments = await _exchangeService.GetInstrumentsAsync(route, source.Token);

        source.Token.ThrowIfCancellationRequested();

        if (!_isReady || !ReferenceEquals(_selectionLoadCts, source) || SelectedExchange != exchange)
            return;

        _catalogInstruments = instruments;
        FilterCatalog();
    }
    /// <summary>Returns the active QUIK terminal configuration shared by the catalog, chart and depth.</summary>
    internal static QuikConnectionOptions QuikConnection()
    {
        var options = QuikConnectionOptions.Load();
        var accounts = App.TradingAccounts.Load();
        var profile = accounts.Profiles.SingleOrDefault(p => p.Id == accounts.ActiveProfiles.GetValueOrDefault("quik"));

        if (profile?.Quik is { } route)
            options = options with { Host = route.Host, Port = route.Port };

        return options;
    }

    /// <summary>Resolves the saved symbol against the full catalog, preserving the listing metadata and ticker casing.</summary>
    internal TradingInstrument? FindQuikListing(string symbol)
    {
        if (QuikChart is not { } chart)
            return null;

        if (string.Equals(chart.Instrument.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
            return chart.Instrument;

        return _catalogInstruments.FirstOrDefault(instrument =>
            string.Equals(instrument.Symbol, symbol, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Opens the chart for listing on the full terminal connection, canceling the preceding selection.</summary>
    internal void SelectQuikListing(TradingInstrument listing, QuikConnectionOptions options)
    {
        var enteringChart = !HasQuikChart;
        _quikChart = (listing, options);
        QuikChartStatus = "";
        _market = MoexMarkets.Boards[listing.Key.Board];
        _selectedSymbol = listing.Symbol;

        if (enteringChart)
            LoadFavoriteTradingPairs();
        else
        {
            OnPropertyChanged(nameof(IsCurrentPairFavorite));
            OnPropertyChanged(nameof(FavoriteActionText));
        }

        NotifyQuikChart();
        OnPropertyChanged(nameof(SelectedSymbol));
        SymbolChanged?.Invoke(_selectedSymbol);
        _ = StartSelectionLoadAsync();
    }

    /// <summary>Retries candle loading for the current QUIK instrument on the selected timeframe.</summary>
    internal Task ReloadQuikChartAsync() => HasQuikChart && !IsBusy ? StartSelectionLoadAsync() : Task.CompletedTask;

    /// <summary>Closes the current QUIK chart and restores the instrument catalog.</summary>
    internal void ShowQuikCatalog()
    {
        _quikChart = null;
        QuikChartStatus = "";
        NotifyQuikChart();
        _ = StartSelectionLoadAsync();
    }

    /// <summary>Updates views that depend on the catalog or chart selection mode.</summary>
    private void NotifyQuikChart()
    {
        OnPropertyChanged(nameof(HasQuikChart));
        OnPropertyChanged(nameof(IsInstrumentCatalogMode));
        OnPropertyChanged(nameof(IsChartMode));
        OnPropertyChanged(nameof(IsBlockingBusy));
        OnPropertyChanged(nameof(ChartRoute));
    }
}
