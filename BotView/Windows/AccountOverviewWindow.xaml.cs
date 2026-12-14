using System.Windows;
using System.Windows.Threading;
using BotView.ViewModels;

namespace BotView.Windows;

public partial class AccountOverviewWindow : Window
{
    private readonly AccountOverviewViewModel _viewModel;
    private readonly DispatcherTimer _timer;

    /// <summary>Creates a separate account view with automatic refresh while the window is open.</summary>
    public AccountOverviewWindow(TradingSessionManager manager, string exchange)
    {
        InitializeComponent();

        _viewModel = new AccountOverviewViewModel(manager, exchange);
        DataContext = _viewModel;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(10) };
        _timer.Tick += async (_, _) => await _viewModel.RefreshAsync();
        Loaded += async (_, _) =>
        {
            _timer.Start();
            await _viewModel.RefreshAsync();
        };
    }

    /// <summary>Stops account overview polling when the window closes.</summary>
    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        _viewModel.Dispose();
        base.OnClosed(e);
    }
}
