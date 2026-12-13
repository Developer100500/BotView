using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BotView.Chart;
using BotView.Chart.TechnicalAnalysis;
using BotView.Database;
using BotView.Models;
using BotView.Services;
using BotView.Services.Integrations.Ccxt;
using BotView.ViewModels;
using System.Windows.Threading;

namespace BotView
{
    /// <summary>Interaction logic for MainWindow.xaml — View adapter for ChartView and dialogs.</summary>
    public partial class MainWindow : Window
    {
        private readonly MainWindowViewModel _viewModel;
        private readonly DispatcherTimer _renderTimeUpdateTimer;
        private readonly DispatcherTimer _quoteUpdateTimer;
        private ContextMenu? _pairContextMenu;
        private Point _favoriteDragStart;
        private TradingPairModel? _draggedFavorite;
        private readonly Dictionary<(string Exchange, string Symbol, TradingEnvironment Environment, TradingMarket Market), Windows.OrderBookWindow> _orderBooks = new();
        private Windows.AccountOrdersWindowRegistry? _ordersWindows;
        private readonly List<Task> _orderBookCleanup = new();
        private Windows.TradingAccountsWindow? _tradingAccountsWindow;
        private readonly Dictionary<(string Connection, InstrumentKey Instrument), Windows.OrderBookWindow> _quikBooks = new();

        /// <summary>Opens the shared binding editor independently of a selected instrument.</summary>
        private void OpenHotkeys(object sender, RoutedEventArgs e)
        {
            try { new Windows.HotkeysSettingsWindow(App.BookCommands) { Owner = this }.ShowDialog(); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Горячие клавиши"); }
        }

        /// <summary>Opens common trading preferences from menu sender on click event e.</summary>
        private void OpenTrailing(object sender, RoutedEventArgs e)
        {
            try
            {
                var route = _viewModel.ChartKey;
                var instrument = new TradingInstrument(route.Listing, route.Symbol, route.Symbol);
                new Windows.InstrumentCommandSettingsWindow(App.BookCommands, route.Connection, instrument, true)
                    { Owner = this }.ShowDialog();
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Трейлинг"); }
        }

        /// <summary>Offers only supported MOEX boards; bonds remain catalog-only.</summary>
        private void CatalogContextMenu(object sender, MouseButtonEventArgs e)
        {
            if (FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject)?.DataContext is not InstrumentCatalogRow row ||
                row.ClassCode is not ("TQBR" or "SPBFUT"))
                return;

            var menu = new ContextMenu();
            var book = new MenuItem { Header = "Стакан · только чтение" };
            book.Click += (_, _) => OpenQuikBook(row.Instrument);
            menu.Items.Add(book);
            ((FrameworkElement)sender).ContextMenu = menu;
            menu.IsOpen = true;
            e.Handled = true;
        }

        /// <summary>Opens a full MOEX listing against an explicit configured terminal endpoint.</summary>
        private void OpenQuikBook(TradingInstrument instrument)
        {
            try
            {
                var options = Configuration.QuikConnectionOptions.Load();
                var accounts = App.TradingAccounts.Load();
                var profile = accounts.Profiles.SingleOrDefault(p => p.Id == accounts.ActiveProfiles.GetValueOrDefault("quik"));

                if (profile?.Quik is { } route)
                    options = options with { Host = route.Host, Port = route.Port };

                var connection = $"quik:{options.Host}:{options.Port}";
                var key = (connection, instrument.Key);

                if (_quikBooks.TryGetValue(key, out var existing))
                {
                    if (existing.WindowState == WindowState.Minimized)
                        existing.WindowState = WindowState.Normal;

                    existing.Activate();

                    return;
                }

                var market = instrument.Key.Market == "futures" ? TradingMarket.MoexFutures : TradingMarket.MoexShares;
                var window = new Windows.OrderBookWindow("quik", instrument.Symbol,
                    new Services.Integrations.Quik.QuikOrderBookService(options), App.TradingSessions,
                    profile?.Environment ?? TradingEnvironment.Production, market,
                    (selected, listing) => (_ordersWindows ??= new(this, App.TradingSessions)).Show(selected, listing),
                    instrument, connection)
                { Owner = this };
                _quikBooks.Add(key, window);
                window.Closed += (_, _) =>
                {
                    _quikBooks.Remove(key);
                    _orderBookCleanup.Add(window.CleanupTask);
                };
                window.Show();
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "QUIK"); }
        }

        public MainWindow()
        {
            InitializeComponent();

            var databaseService = new DatabaseService();
            var metricsController = new MetricsController(App.ExchangeService);

            _viewModel = new MainWindowViewModel(
                databaseService,
                App.DataProvider,
                App.ExchangeService,
                App.MarketDataService,
                metricsController,
                quoteProvider: App.QuoteProvider);
            DataContext = _viewModel;

            SubscribeViewModelEvents();

            _viewModel.Initialize();

            _renderTimeUpdateTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(100)
            };
            _renderTimeUpdateTimer.Tick += (_, _) =>
            {
                if (chartView != null)
                {
                    _viewModel.RenderTime = chartView.LastRenderTimeMs;
                }
            };
            _renderTimeUpdateTimer.Start();

            _quoteUpdateTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMinutes(1)
            };
            _quoteUpdateTimer.Tick += async (_, _) =>
            {
                var moversRefresh = _viewModel.MarketMovers.RefreshAsync();

                if (_viewModel.FuturesQuote is { } quote)
                    await quote.RefreshAsync();

                await moversRefresh;
            };

            chartView.LeftEdgeApproached += OnLeftEdgeApproached;
            chartView.VisibleTimeRangeChanged += _viewModel.RequestComparisonHistory;
            chartView.AddIndicator(new Chart.IndicatorPane.RSIIndicator());
            Loaded += MainWindow_Loaded;
        }

        private void OpenTradingAccounts(object sender, RoutedEventArgs e)
        {
            if (_tradingAccountsWindow is not null)
            {
                if (_tradingAccountsWindow.WindowState == WindowState.Minimized)
                {
                    _tradingAccountsWindow.WindowState = WindowState.Normal;
                }

                _tradingAccountsWindow.Activate();

                return;
            }

            var window = new Windows.TradingAccountsWindow(App.TradingAccounts, App.TradingCredentials, App.AccountVerifier)
            {
                Owner = this
            };
            _tradingAccountsWindow = window;
            window.Closed += (_, _) => _tradingAccountsWindow = null;
            window.Show();
        }

        /// <summary>Connects view model updates to the chart through the UI dispatcher and rejects stale series versions.</summary>
        private void SubscribeViewModelEvents()
        {
            _viewModel.ComparisonSeriesReady += (series, symbol, version) =>
            {
                // Attaches the captured series only if this comparison version still owns the chart.
                void Apply()
                {
                    if (version == _viewModel.CurrentComparisonVersion &&
                        ReferenceEquals(series, _viewModel.CurrentComparisonSeries))
                        chartView.SetComparison(series, symbol);
                }

                if (Dispatcher.CheckAccess())
                    Apply();
                else Dispatcher.Invoke(Apply);
            };
            _viewModel.ComparisonSeriesCleared += version =>
            {
                // Clears the overlay only if the captured cancellation version is still current.
                void Clear()
                {
                    if (version == _viewModel.CurrentComparisonVersion)
                        chartView.ClearComparison();
                }

                if (Dispatcher.CheckAccess())
                    Clear();
                else Dispatcher.Invoke(Clear);
            };
            _viewModel.ComparisonDataChanged += version => Dispatcher.InvokeAsync(() =>
            {
                if (version == _viewModel.CurrentComparisonVersion)
                    chartView.OnComparisonChanged();
            });
            _viewModel.ChartSeriesReady += OnChartSeriesReady;
            _viewModel.ChartSeriesCleared += (timeframe, version) =>
            {
                void Clear()
                {
                    if (version == _viewModel.CurrentSeriesVersion && _viewModel.CurrentSeries == null)
                        chartView.SetSeries(new CandleSeries(), timeframe);
                }

                if (Dispatcher.CheckAccess())
                    Clear();
                else Dispatcher.Invoke(Clear);
            };
            _viewModel.LiveCandleUpdated += c =>
            {
                var series = _viewModel.CurrentSeries;
                var version = _viewModel.CurrentSeriesVersion;
                Dispatcher.InvokeAsync(() =>
                {
                    if (version == _viewModel.CurrentSeriesVersion && ReferenceEquals(series, _viewModel.CurrentSeries))
                        chartView.OnLiveCandleUpdated();
                });
            };
            _viewModel.CandleClosed += closed =>
            {
                var series = _viewModel.CurrentSeries;
                var version = _viewModel.CurrentSeriesVersion;
                Dispatcher.InvokeAsync(() =>
                {
                    if (version == _viewModel.CurrentSeriesVersion && ReferenceEquals(series, _viewModel.CurrentSeries))
                        chartView.OnCandleClosed();
                });
            };
            _viewModel.OlderCandlesLoaded += arr =>
            {
                var series = _viewModel.CurrentSeries;
                var version = _viewModel.CurrentSeriesVersion;
                Dispatcher.InvokeAsync(() =>
                {
                    if (version == _viewModel.CurrentSeriesVersion && ReferenceEquals(series, _viewModel.CurrentSeries))
                        chartView.OnHistoryExtended();
                });
            };
            _viewModel.DrawingToolRequested += OnDrawingToolRequested;
            _viewModel.SnapLastToRightRequested += () => chartView.SnapLastCandleToRightEdge();
            _viewModel.ResetVerticalScaleRequested += () => chartView.ResetPriceScaleToCurrentPrice();
            _viewModel.ShowMetricsRequested += OnShowMetricsRequested;
            _viewModel.ExportMetricsRequested += OnExportMetricsRequested;
            _viewModel.ErrorOccurred += OnErrorOccurred;
            _viewModel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MainWindowViewModel.ChartRoute))
                    UpdateBookOverlay();

                if (args.PropertyName == nameof(MainWindowViewModel.SelectedExchange))
                {
                    ++_selectionVersion;
                    MarketChoice.SelectedIndex = 0;
                    QuikStatus.Text = "Свечи QUIK пока недоступны";
                }
            };
            _viewModel.SymbolChanged += OnSymbolChanged;
            _viewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainWindowViewModel.IsBusy))
                {
                    Cursor = _viewModel.IsBusy ? Cursors.Wait : Cursors.Arrow;
                }
            };
        }

        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            _quoteUpdateTimer.Start();

            if (_viewModel.FuturesQuote is { } quote)
            {
                _ = quote.RefreshAsync();
            }

            await _viewModel.StartAsync();
        }

        private void TxtSymbolSearch_GotFocus(object sender, RoutedEventArgs e)
        {
            if (_viewModel.SearchResults.Count > 0)
            {
                _viewModel.IsSearchDropdownOpen = true;
            }
        }

        private void TxtSymbolSearch_LostFocus(object sender, RoutedEventArgs e)
        {
            // Delay so ListBox click can run before popup closes.
            Dispatcher.BeginInvoke(() =>
            {
                if (!txtSymbolSearch.IsKeyboardFocusWithin && !lstSearchResults.IsKeyboardFocusWithin &&
                    _pairContextMenu?.IsOpen != true)
                {
                    _viewModel.IsSearchDropdownOpen = false;
                }
            }, System.Windows.Threading.DispatcherPriority.Background);
        }

        private void SearchResults_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not ListBox listBox)
            {
                return;
            }

            var item = ItemsControl.ContainerFromElement(listBox, e.OriginalSource as DependencyObject) as ListBoxItem;

            if (item?.DataContext is string symbol)
            {
                SelectPair(symbol, e);
                e.Handled = true;
            }
        }

        private void lstTradingPairs_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _draggedFavorite = null;

            if (e.OriginalSource is not DependencyObject source || FindAncestor<Button>(source) != null)
            {
                return;
            }

            var item = ItemsControl.ContainerFromElement(lstTradingPairs, source) as ListBoxItem;

            if (item?.DataContext is not TradingPairModel pair)
            {
                return;
            }

            SelectPair(pair.Symbol, e);

            if (e.Handled)
                return;

            _favoriteDragStart = e.GetPosition(null);
            _draggedFavorite = pair;
        }

        private void lstTradingPairs_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || _draggedFavorite is null)
            {
                return;
            }

            Point position = e.GetPosition(null);

            if (Math.Abs(position.Y - _favoriteDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            TradingPairModel dragged = _draggedFavorite;
            _draggedFavorite = null;
            DragDrop.DoDragDrop(lstTradingPairs, dragged, DragDropEffects.Move);
        }

        private void lstTradingPairs_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(typeof(TradingPairModel))
                ? DragDropEffects.Move
                : DragDropEffects.None;
            e.Handled = true;
        }

        private void lstTradingPairs_Drop(object sender, DragEventArgs e)
        {
            if (e.Data.GetData(typeof(TradingPairModel)) is not TradingPairModel dragged)
            {
                return;
            }

            int oldIndex = _viewModel.favTradingPairs.IndexOf(dragged);

            if (oldIndex < 0)
            {
                return;
            }

            int insertIndex = _viewModel.favTradingPairs.Count;

            if (e.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(lstTradingPairs, source) is ListBoxItem container &&
                container.DataContext is TradingPairModel target)
            {
                insertIndex = _viewModel.favTradingPairs.IndexOf(target);

                if (e.GetPosition(container).Y > container.ActualHeight / 2)
                {
                    insertIndex++;
                }
            }

            if (oldIndex < insertIndex)
            {
                insertIndex--;
            }

            insertIndex = Math.Clamp(insertIndex, 0, _viewModel.favTradingPairs.Count - 1);

            if (oldIndex != insertIndex)
            {
                _viewModel.MoveFavorite(oldIndex, insertIndex);
            }

            e.Handled = true;
        }

        private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
        {
            while (current != null)
            {
                if (current is T match)
                {
                    return match;
                }

                current = VisualTreeHelper.GetParent(current);
            }

            return null;
        }

        // RMB on a trading pair item
        private void Pair_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_viewModel.IsInstrumentCatalogMode)
                return;
            if (sender is not FrameworkElement target)
                return;

            var menu = Views.CoinInfoContextMenu.Create(target, pair =>
            {
                _viewModel.IsSearchDropdownOpen = false;
                _viewModel.IsComparisonDropdownOpen = false;
                new Windows.CoinInfoWindow(pair, App.CoinInfoProvider) { Owner = this }.Show();
            }, (symbol, market) => OpenOrderBook(symbol, market, false, true));

            if (menu is null)
                return;
            if (_pairContextMenu is not null)
                _pairContextMenu.IsOpen = false;

            _pairContextMenu = menu;
            menu.Closed += (_, _) =>
            {
                if (ReferenceEquals(_pairContextMenu, menu))
                    _pairContextMenu = null;
                if (!txtSymbolSearch.IsKeyboardFocusWithin && !lstSearchResults.IsKeyboardFocusWithin)
                    _viewModel.IsSearchDropdownOpen = false;
                if (!txtComparisonSearch.IsKeyboardFocusWithin)
                    _viewModel.IsComparisonDropdownOpen = false;
            };
            // Handle the preview event so right-clicking a row does not switch the chart.
            e.Handled = true;
            target.ContextMenu = menu;
            menu.IsOpen = true;
        }

        private CancellationTokenSource? _listingLoad;
        private int _selectionVersion;
        private Windows.OrderBookWindow? _linkedBook;

        /// <summary>Links window only while its connection, market and symbol match the chart.</summary>
        private void LinkBook(Windows.OrderBookWindow window)
        {
            _linkedBook = window;
            UpdateBookOverlay();
        }

        /// <summary>Copies exact order and hover prices only from the linked book.</summary>
        private void UpdateBookOverlay()
        {
            var key = _viewModel.ChartKey;

            if (_linkedBook?.DataContext is OrderBookViewModel vm && vm.Exchange == key.Exchange &&
                vm.Symbol == key.Symbol && vm.Environment == key.Environment && vm.Market == key.Market)
            {
                var ladder = _linkedBook.Ladder;
                var hover = ladder.IsMouseOver ? ladder.PriceAt(Mouse.GetPosition(ladder)) : null;
                chartView.SetBookPrices(hover, vm.OwnOrders.Where(o => !TradingAccountSession.Terminal(o.State))
                    .Select(o => o.Trigger ?? o.Price).OfType<decimal>().Distinct().ToArray());
            }
            else
                chartView.SetBookPrices(null, []);
        }


        /// <summary>Resolves the network of the active account on exchange.</summary>
        private static TradingEnvironment Network(string exchange)
        {
            var settings = App.TradingAccounts.Load();
            var id = settings.ActiveProfiles.GetValueOrDefault(exchange);

            return settings.Profiles.FirstOrDefault(p => p.Id == id && p.Exchange == exchange)?.Environment
                ?? TradingEnvironment.Production;
        }

        /// <summary>Changes the search market using the selector sender and selection event e.</summary>
        private async void MarketChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_viewModel is null || MarketTabs is null)
                return;

            var version = ++_selectionVersion;
            bool spot = MarketChoice.SelectedIndex == 0;
            MarketTabs.SelectedIndex = 0;
            Losers.IsEnabled = Gainers.IsEnabled = spot;
            Losers.ToolTip = Gainers.ToolTip = spot ? null : "Лидеры фьючерсов недоступны";

            try
            {
                await _viewModel.LoadMarketAsync(spot ? TradingMarket.CryptoSpot : TradingMarket.UsdtFutures,
                    Network(_viewModel.SelectedExchange));
            }
            catch (Exception ex)
            {
                if (version == _selectionVersion && IsLoaded)
                    MessageBox.Show(this, ex.Message, "Каталог недоступен");
            }
        }

        /// <summary>Links a supported catalog row under pointer event e in grid sender.</summary>
        private void CatalogPressed(object sender, MouseButtonEventArgs e)
        {
            if (Keyboard.Modifiers != ModifierKeys.Control ||
                FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject)?.DataContext is not InstrumentCatalogRow row ||
                row.ClassCode is not ("TQBR" or "SPBFUT"))
                return;

            e.Handled = true;
            QuikStatus.Text = $"{row.ClassCode} · {row.Instrument.Symbol} · Свечи QUIK пока недоступны";
            OpenQuikBook(row.Instrument);
        }

        /// <summary>Handles pointer event e on the mover button sender before its command fires.</summary>
        private void MoverPressed(object sender, MouseButtonEventArgs e)
        {
            if (sender is Button { DataContext: MarketMover mover })
            {
                SelectPair(mover.Symbol, e);
                e.Handled = true;
            }
        }

        /// <summary>Resolves symbol before selection and handles Ctrl in pointer event e before drag.</summary>
        private void SelectPair(string symbol, MouseButtonEventArgs e)
        {
            bool link = Keyboard.Modifiers == ModifierKeys.Control;
            e.Handled = link;
            var market = MarketChoice.SelectedIndex == 1 ? TradingMarket.UsdtFutures : TradingMarket.CryptoSpot;
            OpenOrderBook(symbol, market, true, link);
        }

        /// <summary>Resolves symbol on market once, then applies the chart and book flags independently.</summary>
        private async void OpenOrderBook(string symbol, TradingMarket market, bool chart, bool book)
        {
            if (_viewModel.IsInstrumentCatalogMode)
                return;

            _listingLoad?.Cancel();
            using var load = new CancellationTokenSource();
            _listingLoad = load;
            int version = ++_selectionVersion;
            var exchange = _viewModel.SelectedExchange;
            TradingEnvironment environment;
            TradingInstrument listing;

            try
            {
                environment = Network(exchange);

                if (market == TradingMarket.CryptoSpot)
                    symbol = symbol.Split(':')[0];

                var candidates = await _viewModel.ListingsAsync(symbol, market, environment, load.Token);

                if (version != _selectionVersion || !IsLoaded || exchange != _viewModel.SelectedExchange)
                    return;

                if (candidates.Length == 0)
                {
                    MessageBox.Show(this, "Инструмент недоступен на выбранном рынке и в этой сети.");
                    return;
                }

                var preferred = candidates.SingleOrDefault(i => i.Symbol == symbol + ":USDT");

                if (candidates.Length == 1 || (chart && preferred is not null))
                    listing = preferred ?? candidates[0];
                else
                {
                    var selection = new Windows.ContractSelectionWindow(candidates.Select(i => i.Symbol).ToArray()) { Owner = this };

                    if (selection.ShowDialog() != true)
                        return;

                    listing = candidates.Single(i => i.Symbol == selection.SelectedContract);
                }

                symbol = listing.Symbol;

                if (environment != Network(exchange) || version != _selectionVersion)
                    return;
            }
            catch (OperationCanceledException) when (load.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                if (version == _selectionVersion && IsLoaded)
                    MessageBox.Show(this, ex.Message, "Выбор инструмента");

                return;
            }

            finally
            {
                if (_listingLoad == load)
                    _listingLoad = null;
            }

            _viewModel.IsSearchDropdownOpen = false;
            _viewModel.IsComparisonDropdownOpen = false;

            if (chart)
                _viewModel.SelectListing(symbol, market, environment);
            if (!book)
                return;

            var key = (Exchange: exchange, Symbol: symbol, Environment: environment, Market: market);

            if (_orderBooks.TryGetValue(key, out var existing))
            {
                if (chart)
                    LinkBook(existing);

                if (existing.WindowState == WindowState.Minimized)
                    existing.WindowState = WindowState.Normal;

                existing.Activate();

                return;
            }

            var window = new Windows.OrderBookWindow(key.Exchange, symbol, App.OrderBookService, App.TradingSessions, environment, market,
                (profile, instrument) => (_ordersWindows ??= new(this, App.TradingSessions)).Show(profile, instrument), listing)
            { Owner = this };
            _orderBooks.Add(key, window);
            window.Ladder.MouseMove += (_, _) => UpdateBookOverlay();
            window.Ladder.MouseLeave += (_, _) => UpdateBookOverlay();
            ((OrderBookViewModel)window.DataContext).PropertyChanged += (_, _) =>
            {
                if (window == _linkedBook)
                    UpdateBookOverlay();
            };

            if (chart)
                LinkBook(window);

            window.Closed += (_, _) =>
            {
                if (_linkedBook == window)
                {
                    _linkedBook = null;
                    UpdateBookOverlay();
                }

                _orderBooks.Remove(key);
                _orderBookCleanup.RemoveAll(t => t.IsCompletedSuccessfully);
                _orderBookCleanup.Add(window.CleanupTask);
            };
            window.Show();
        }

        /// <summary>Opens comparison results on focus; sender identifies the input and e carries its focus event.</summary>
        private void TxtComparisonSearch_GotFocus(object sender, RoutedEventArgs e)
        {
            if (_viewModel.ComparisonSearchResults.Count > 0)
                _viewModel.IsComparisonDropdownOpen = true;
        }

        /// <summary>Closes comparison results after focus leaves; sender identifies the input and e carries the event.</summary>
        private void TxtComparisonSearch_LostFocus(object sender, RoutedEventArgs e)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!txtComparisonSearch.IsKeyboardFocusWithin && _pairContextMenu?.IsOpen != true)
                    _viewModel.IsComparisonDropdownOpen = false;
            }, System.Windows.Threading.DispatcherPriority.Background);
        }

        /// <summary>Selects the clicked comparison row from sender and consumes the pointer event e.</summary>
        private void ComparisonResults_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not ListBox listBox)
                return;

            var item = ItemsControl.ContainerFromElement(listBox, e.OriginalSource as DependencyObject) as ListBoxItem;

            if (item?.DataContext is string symbol)
            {
                _viewModel.SelectComparisonResultCommand.Execute(symbol);
                e.Handled = true;
            }
        }

        private void OnChartSeriesReady(ICandleSeriesReader series, string timeframe, bool useLiveLayout, int version)
        {
            void Apply()
            {
                if (version != _viewModel.CurrentSeriesVersion || !ReferenceEquals(series, _viewModel.CurrentSeries))
                    return;

                chartView.SetSeries(series, timeframe);

                if (useLiveLayout)
                {
                    chartView.ResetTimeScaleToTimeframe();
                    chartView.SnapLastCandleToRightEdge();
                    chartView.ResetPriceScaleToCurrentPrice();
                }
                else
                {
                    chartView.FitToData();
                }
            }

            if (Dispatcher.CheckAccess())
            {
                Apply();
            }
            else
            {
                Dispatcher.Invoke(Apply);
            }
        }

        private async void OnLeftEdgeApproached()
        {
            await _viewModel.LoadOlderAsync();
        }

        private void OnDrawingToolRequested(TechnicalAnalysisToolType toolType)
        {
            chartView.CloseToolContextMenu();
            chartView.BeginToolCreation(toolType);
        }

        private async void OnSymbolChanged(string symbol)
        {
            if (Dispatcher.CheckAccess())
                await chartView.SetSymbolAsync(symbol);
            else
                await Dispatcher.InvokeAsync(() => chartView.SetSymbolAsync(symbol)).Task.Unwrap();
        }

        private void OnShowMetricsRequested(string summary)
        {
            var metricsWindow = new Windows.MetricsWindow(summary)
            {
                Owner = this
            };
            metricsWindow.ShowDialog();
        }

        private void OnExportMetricsRequested(string csvData)
        {
            var saveFileDialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export performance metrics",
                Filter = "CSV files (*.csv)|*.csv|Text files (*.txt)|*.txt|All files (*.*)|*.*",
                DefaultExt = "csv",
                FileName = $"performance_metrics_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
            };

            if (saveFileDialog.ShowDialog() != true)
            {
                return;
            }

            System.IO.File.WriteAllText(saveFileDialog.FileName, csvData);
            MessageBox.Show(
                $"Performance metrics successfully exported to:\n{saveFileDialog.FileName}",
                "Export complete",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        private void OnErrorOccurred(string title, string message)
        {
            void Show() => MessageBox.Show(message, title, MessageBoxButton.OK,
                title.Contains("exchange", StringComparison.OrdinalIgnoreCase)
                    ? MessageBoxImage.Warning
                    : MessageBoxImage.Error);

            if (Dispatcher.CheckAccess())
            {
                Show();
            }
            else
            {
                Dispatcher.Invoke(Show);
            }
        }

        /// <summary>Closes all market and account views, then releases application display resources.</summary>
        protected override void OnClosed(EventArgs e)
        {
            try
            {
                _ordersWindows?.CloseAll();

                _listingLoad?.Cancel();
                foreach (var window in _orderBooks.Values.ToArray()) window.Close();

                foreach (var window in _quikBooks.Values.ToArray()) window.Close();

                Task.WhenAll(_orderBookCleanup).GetAwaiter().GetResult();
                _renderTimeUpdateTimer.Stop();
                _quoteUpdateTimer.Stop();

                if (chartView != null)
                {
                    chartView.SaveTools();
                }

                _viewModel.Dispose();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error during cleanup: {ex.Message}");
            }

            base.OnClosed(e);
        }
    }
}
