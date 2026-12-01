using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using BotView.Models;
using BotView.Services;

namespace BotView.ViewModels;

public sealed class FuturesQuoteViewModel : INotifyPropertyChanged, IDisposable
{
    public const string Symbol = "ES=F";

    private static readonly CultureInfo DisplayCulture = CultureInfo.GetCultureInfo("ru-RU");
    private readonly IQuoteProvider _provider;
    private readonly CancellationTokenSource _lifetime = new();
    private int _refreshing;
    private bool _disposed;
    private string _priceText = "—";
    private string _directionText = "Loading…";
    private string _changeText = "—";
    private string _statusText = "Loading quote…";
    private string _changeColor = "#94A3B8";

    public FuturesQuoteViewModel(IQuoteProvider provider) =>
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));

    /// <summary>The latest formatted futures price, or an em dash when the quote is unavailable.</summary>
    public string PriceText { get => _priceText; private set => Set(ref _priceText, value); }

    //public string DirectionText { get => _directionText; private set => Set(ref _directionText, value); }

    /// <summary>The change in points and percent from the 9:30 a.m. New York open or the previous close.</summary>
    public string ChangeText { get => _changeText; private set => Set(ref _changeText, value); }

    /// <summary>The quote source and any delay indicator, loading message, or retrieval error.</summary>
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }

    /// <summary>The foreground color that indicates whether the price rose, fell, or has no displayed change.</summary>
    public string ChangeColor { get => _changeColor; private set => Set(ref _changeColor, value); }

    public event PropertyChangedEventHandler? PropertyChanged;

    /** <summary>
     Refreshes the quote for the futures symbol. This method should be called periodically to keep the quote up to date;
     in the application, it is invoked approximately every minute via a timer in MainWindow.xaml.cs.
     </summary> */
    public async Task RefreshAsync()
    {
        if (_disposed || Interlocked.Exchange(ref _refreshing, 1) != 0)
            return;

        try
        {
            MarketQuote quote = await _provider.GetQuoteAsync(Symbol, _lifetime.Token);

            if (_disposed)
                return;

            PriceText = quote.LastPrice.ToString("N2", DisplayCulture);

            PriceMovement? morningMovement = MorningMovementCalculator.Calculate(quote);
            PriceMovement? movement = morningMovement ?? (quote.PreviousClose is > 0
                ? new PriceMovement(quote.PreviousClose.Value, quote.LastPrice, quote.AsOf)
                : null);

            if (movement is null)
            {
                StatusText = $"{quote.Source} (No reference price)";
                ChangeText = "—";
                ChangeColor = "#94A3B8";
            }
            else
            {
                ChangeColor = movement.ChangePoints switch
                {
                    > 0 => "#22C55E",
                    < 0 => "#EF4444",
                    _ => "#94A3B8"
                };
                ChangeText = $"{movement.ChangePoints.ToString("+0.00;-0.00;0.00", DisplayCulture)} pts. " +
                    $"({movement.ChangePercent.ToString("+0.00;-0.00;0.00", DisplayCulture)}%)";
            }

            var source = quote.IsDelayed ? $"{quote.Source} (delayed)" : quote.Source;
            StatusText = $"{source}";
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // Window closed while a request was in progress.
        }
        catch (Exception ex)
        {
            if (_disposed)
                return;

            PriceText = "—";
            //DirectionText = "Котировка недоступна";
            ChangeText = "—";
            ChangeColor = "#94A3B8";
            StatusText = $"Could not retrieve quote: {ex.Message}";
        }
        finally
        {
            Interlocked.Exchange(ref _refreshing, 0);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private void Set(ref string field, string value, [CallerMemberName] string? name = null)
    {
        if (field == value)
            return;

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
