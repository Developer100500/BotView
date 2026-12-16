using System.Windows;
using System.Windows.Threading;
using BotView.ViewModels;
using BotView.Models;
using BotView.Services;
using System.Text.Json;
using BotView.Services.OrderBooks.Commands;

namespace BotView.Windows;

public partial class OrderBookWindow : Window, ICommandInvocationHandler
{
    private readonly BookCommandSettingsStore _store = Application.Current is App ? App.BookCommands :
        new BookCommandSettingsStore(System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{Guid.NewGuid():N}.json"));
    private readonly OrderBookViewModel _viewModel;
    private readonly DispatcherTimer _timer;
    private BookCommandController? _commands;
    public Task CleanupTask { get; private set; } = Task.CompletedTask;

    /// <summary>Opens a network-specific book and delegates standalone account windows to its MainWindow owner.</summary>
    public OrderBookWindow(
            string exchange,
            string symbol,
            IOrderBookService service,
            TradingSessionManager? trading = null,
            TradingEnvironment environment = TradingEnvironment.Production,
            TradingMarket market = TradingMarket.CryptoSpot,
            Action<TradingAccountProfile, InstrumentKey>? showOrders = null,
            TradingInstrument? instrument = null,
            string? connectionId = null,
            BotView.Configuration.QuikConnectionOptions? quikOptions = null)
    {
        InitializeComponent();
        _viewModel = new OrderBookViewModel(exchange, symbol, service, trading, environment, market, instrument, connectionId, quikOptions);
        
        Ladder.OrdersRequested += ShowOrders;
        OrdersButton.Click += (_, _) => ShowOrders();

        // Opens the independent account window for the current listing.
        void ShowOrders()
        {
            if (_viewModel.CanOpenOrders && _viewModel.SelectedAccount is { } profile)
                showOrders?.Invoke(profile, _viewModel.TradingInstrument);
        }

        DataContext = _viewModel;

        try
        {
            _commands = new BookCommandController(
                            _viewModel.ConnectionId,
                            _viewModel.TradingInstrument,
                            _store,
                            this,
                            () => (_viewModel.SelectedAccount?.Id,
                                _viewModel.ConnectedAccountId ?? (_viewModel.SelectedAccount?.Quik is { } q
                                    ? $"{q.FirmId}/{q.TradeAccount}/{q.ClientCode}/{q.LimitKind}" : null)));

            _commands.Released += _viewModel.ReleaseHold;
            _commands.SlotSelected += _viewModel.ApplySlot;
            _commands.Changed += RefreshCommands;
            _commands.SettingsRequested += OpenInstrumentSettings;

            App.CommandInput?.Register(Ladder, _commands);
            _store.Changed += ReloadCommandSettings;

            _viewModel.PropertyChanged += (_, _) => RefreshDraft();
            ApplyPreset();
            RefreshCommands();
        }
        catch (Exception ex)
                when (ex is System.IO.IOException or System.IO.InvalidDataException or
                JsonException or UnauthorizedAccessException)
        {
            MouseTradingCheckBox.IsEnabled = false;
            CommandStatus.Text = $"Настройки команд не загружены: {ex.Message}";
        }

        CommandSettingsButton.Click += (_, _) => OpenInstrumentSettings();
        LargeText.Checked += (_, _) => Ladder.SetLarge(true);
        LargeText.Unchecked += (_, _) => Ladder.SetLarge(false);
        Activated += (_, _) => _activatedWithButton = System.Windows.Input.Mouse.LeftButton == System.Windows.Input.MouseButtonState.Pressed ||
            System.Windows.Input.Mouse.RightButton == System.Windows.Input.MouseButtonState.Pressed;
        PreviewMouseUp += (_, _) => _activatedWithButton = false;
        MouseTradingCheckBox.Checked += (_, _) =>
        {
            if (_warned)
                return;

            _warned = true;
            var warning = _viewModel.IsQuik
                ? "Пробел снимает заявки и защиту. Esc закрывает всю позицию этого инструмента на выбранном счёте, включая ранее купленные бумаги."
                : "Пробел снимает заявки, включая защиту. Esc также закрывает позиции фьючерсов. На споте баланс не продаётся. Проверьте счёт и сеть.";
            MessageBox.Show(this, warning, "Быстрая торговля");
        };

        Deactivated += (_, _) =>
        {
            _commands?.ReleaseHeld();
            _commands?.Reset();
        };
        Ladder.LostKeyboardFocus += (_, _) => _commands?.Reset();
        Ladder.MouseLeave += (_, _) => { if (_commands?.ActiveMode is not null) _commands.Reset(); };
        Root.Configure(BookHeader, DepthSettings, ConnectionStatus, TradeActions, TradeScroll);
        // update order book every 50ms
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += (_, _) => _viewModel.Refresh();
        SourceInitialized += (_, _) => PositionBook();
        Loaded += async (_, _) =>
        {
            _timer.Start();
            await _viewModel.StartAsync();
        };
    }

    private string PlacementFile => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BotView",
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            _viewModel.ConnectionId + _viewModel.TradingInstrument))) + ".bounds");

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public int Left, Top, Right, Bottom;
        public int WorkLeft, WorkTop, WorkRight, WorkBottom;
        public int Flags;
    }

    /// <summary>Finds the monitor nearest to window using the fallback flags.</summary>
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    /// <summary>Fills info with physical bounds of monitor.</summary>
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    /// <summary>Converts the working area of the monitor hosting owner to WPF units.</summary>
    private static Rect OwnerWorkArea(Window owner)
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(owner).Handle;
        var info = new MonitorInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<MonitorInfo>() };

        if (!GetMonitorInfo(MonitorFromWindow(handle, 2), ref info))
            return SystemParameters.WorkArea;

        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(owner);
        return new Rect(info.WorkLeft / dpi.DpiScaleX, info.WorkTop / dpi.DpiScaleY,
            (info.WorkRight - info.WorkLeft) / dpi.DpiScaleX, (info.WorkBottom - info.WorkTop) / dpi.DpiScaleY);
    }

    /// <summary>Restores on-screen bounds or docks beside the owner's graph on the current monitor.</summary>
    private void PositionBook()
    {
        if (Owner is not MainWindow owner)
            return;

        var work = OwnerWorkArea(owner);
        var bounds = owner.WindowState == WindowState.Maximized ? work :
            new Rect(owner.Left, owner.Top, owner.ActualWidth, owner.ActualHeight);
        var chartEdge = owner.chartView.TranslatePoint(new Point(owner.chartView.ActualWidth, 0), owner);
        var target = new Rect(_viewModel.IsQuik ? bounds.Right - Width : bounds.Left + chartEdge.X,
            bounds.Top + chartEdge.Y, Width, Height);

        try
        {
            if (System.IO.File.Exists(PlacementFile))
            {
                var saved = Rect.Parse(System.IO.File.ReadAllText(PlacementFile));

                if (!saved.IsEmpty && work.Contains(saved))
                    target = saved;
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or FormatException or UnauthorizedAccessException) { }

        Width = Math.Min(target.Width, work.Width);
        Height = Math.Min(target.Height, work.Height);
        Left = Math.Clamp(target.Left, work.Left, work.Right - Width);
        Top = Math.Clamp(target.Top, work.Top, work.Bottom - Height);
    }

    /// <summary>Applies imports and edits to all open books on their owning UI thread.</summary>
    private void ReloadCommandSettings()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(ReloadCommandSettings);

            return;
        }

        try
        {
            _commands?.Reload();
            ApplyPreset();
        }
        catch (Exception ex) { CommandStatus.Text = ex.Message; }
    }

    /// <summary>Opens a detached settings draft; its controls never reference real trading commands.</summary>
    private void OpenInstrumentSettings()
    {
        try
        {
            var instrument = _viewModel.ListedInstrument;
            var window = instrument is not null
                ? new InstrumentCommandSettingsWindow(_store, _viewModel.ConnectionId, instrument)
                : new InstrumentCommandSettingsWindow(_store, _viewModel.ConnectionId, _viewModel.TradingInstrument, _viewModel.Symbol,
                    _viewModel.IsFutures ? QuantityUnit.Contracts : QuantityUnit.BaseAsset,
                    _viewModel.Symbol.Split('/').Last().Split(':')[0]);

            window.Owner = this;
            window.ShowDialog();
            _commands?.Reload();
        }
        catch (Exception ex) { CommandStatus.Text = ex.Message; }
    }

    private bool _warned;
    private bool _activatedWithButton;
    private string? _preset;
    internal bool AcceptPointer => IsActive && !_activatedWithButton;

    /// <summary>Applies only changed settings so unrelated book edits preserve the manual draft.</summary>
    private void ApplyPreset()
    {
        if (_commands is not { } commands)
            return;

        var settings = commands.Settings;
        _viewModel.UpdatePreferences(settings);
        var value = settings.GetVolume();
        var preset = $"{settings.SelectedVolume}/{value}/{settings.Monetary}";

        if (_preset != preset)
        {
            _preset = preset;
            _viewModel.ApplySlot(settings);
        }
    }

    /// <summary>Displays the actual draft and current preset index.</summary>
    private void RefreshDraft()
    {
        if (_commands is { } commands)
            WorkingVolumeUnits.Text = $"#{commands.Settings.SelectedVolume + 1} · {_viewModel.DraftSummary}";
    }

    /// <summary>Shows the active gesture or the most recent command status.</summary>
    private void RefreshCommands()
    {
        RefreshDraft();
        CommandStatus.Text = _commands?.ActiveMode ?? _commands?.LastResult?.Message ?? "Home · F4 · F6 · F8";
    }

    /// <summary>Routes invocation to local controls, the guarded trading path or an explicit refusal.</summary>
    public CommandInvocationResult Invoke(CommandInvocation invocation)
    {
        var command = invocation.Command;
        var status = InvocationStatus.Local;
        var message = BookCommandCatalog.All.Single(d => d.Id == command).Label;

        switch (command)
        {
            case BookCommand.Center:
                _viewModel.CenterCommand.Execute(null);
                break;
            case BookCommand.Orders:
                OrdersButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                break;
            case BookCommand.Manual:
                FormToggle.IsChecked = FormToggle.IsChecked != true;
                break;
            case BookCommand.DisplayUnits:
                _viewModel.VolumeCurrency = _viewModel.VolumeCurrency == OrderBookVolumeCurrency.Base
                    ? OrderBookVolumeCurrency.Quote : OrderBookVolumeCurrency.Base;
                message = _viewModel.VolumeCurrency == OrderBookVolumeCurrency.Base ? _viewModel.BaseHeader : _viewModel.QuoteHeader;
                break;
            case BookCommand.PriceStepWheel:
            case BookCommand.IncreaseStep:
            case BookCommand.DecreaseStep:
                var steps = _viewModel.Multipliers;
                int index = Array.IndexOf(steps, _viewModel.Multiplier);
                int delta = invocation.WheelDelta ?? (command == BookCommand.IncreaseStep ? 1 : -1);
                _viewModel.Multiplier = steps[Math.Clamp(index + Math.Sign(delta), 0, steps.Length - 1)];
                message = _viewModel.StepText;
                break;
            case BookCommand.HoldLong:
            case BookCommand.HoldShort:
            case BookCommand.TakeProfit:
            case BookCommand.StopLoss:
            case BookCommand.CancelAll:
            case BookCommand.Flatten:
            case BookCommand.CancelLimits:
            case BookCommand.BestBuy:
            case BookCommand.BestSell:
            case BookCommand.MarketBuy:
            case BookCommand.MarketSell:
            case BookCommand.TriggerEntry when invocation.Button == System.Windows.Input.MouseButton.Right:
                if (!_viewModel.MouseTrading)
                {
                    status = InvocationStatus.Unsupported;
                    message = "Режим просмотра";
                    break;
                }

                status = InvocationStatus.Pending;
                _ = _viewModel.QuickAsync(invocation, ids => MessageBox.Show(this, ids,
                    "Снять лимитные заявки?", MessageBoxButton.YesNo) == MessageBoxResult.Yes);
                break;
            default:
                status = InvocationStatus.Unsupported;
                message += " · недоступно";
                break;
        }

        return new CommandInvocationResult(status, invocation, message);
    }

    /// <summary>Stops the public book and UI timer while independent account windows remain open.</summary>
    protected override void OnClosed(EventArgs e)
    {
        _viewModel.ReleaseHold();
        _timer.Stop();

        if (Application.Current is App && IsInitialized && !RestoreBounds.IsEmpty)
        {
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PlacementFile)!);
                System.IO.File.WriteAllText(PlacementFile, RestoreBounds.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { }
        }

        App.CommandInput?.Unregister(Ladder);
        _store.Changed -= ReloadCommandSettings;
        CleanupTask = _viewModel.DisposeAsync().AsTask();
        base.OnClosed(e);
    }
}
