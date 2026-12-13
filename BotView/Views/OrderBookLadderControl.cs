using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using BotView.Models;
using BotView.ViewModels;

namespace BotView.Views;

/// <summary>Draws only visible price steps, keeping both memory and rendering bounded.</summary>
public sealed class OrderBookLadderControl : FrameworkElement
{
    public const double RowHeight = 16;
    internal event Action? OrdersRequested;
    private double _height = RowHeight;
    private double _font = 12;

    /// <summary>Updates ladder typography using large for the accessible size.</summary>
    internal void SetLarge(bool large)
    {
        _height = large ? 21 : RowHeight;
        _font = large ? 15 : 12;
        InvalidateVisual();
    }
    private static readonly Brush AskBackground = Frozen("#34212C");
    private static readonly Brush BidBackground = Frozen("#102E32");
    private static readonly Brush NeutralBackground = Frozen("#111827");
    private static readonly Brush AskVolume = Frozen("#763945");
    private static readonly Brush BidVolume = Frozen("#156259");
    private static readonly Brush Ink = Frozen("#F1F5F9");
    private static readonly Brush MutedInk = Frozen("#9AAABC");
    private static readonly Pen BestPen = CreateBestPen();
    private IReadOnlyList<OrderBookRow> _rows = [];
    private OrderBookViewModel? _viewModel;

    /// <summary>Returns only an actually painted row; margins and unloaded depth remain unknown.</summary>
    internal decimal? PriceAt(Point position)
    {
        var index = (int)(position.Y / _height);

        return position.X >= 0 && position.X < ActualWidth && position.Y >= 0 && position.Y < ActualHeight &&
            index >= 0 && index < _rows.Count ? _rows[index].Price : null;
    }

    /// <summary>Attaches to the displayed book and invalidates only the visible ladder.</summary>
    public OrderBookLadderControl()
    {
        ClipToBounds = true;
        Focusable = true;
        DataContextChanged += (_, _) =>
        {
            if (_viewModel is not null)
                _viewModel.PropertyChanged -= OnChanged;

            _viewModel = DataContext as OrderBookViewModel;

            if (_viewModel is not null)
                _viewModel.PropertyChanged += OnChanged;

            InvalidateVisual();
        };
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e) => InvalidateVisual();

    /// <summary>Draws visible quantity/value rows; missing depth or monetary valuation is shown as an em dash.</summary>
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        dc.DrawRectangle(NeutralBackground, null, new Rect(RenderSize));
        _rows = _viewModel?.GetRows((int)(ActualHeight / _height)) ?? [];
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        var pointer = IsMouseOver ? Mouse.GetPosition(this) : new Point(-1, -1);

        for (var i = 0; i < _rows.Count; i++)
        {
            var row = _rows[i];
            var y = i * _height;
            var rect = new Rect(0, y, ActualWidth, _height);
            var spread = row.Side == OrderBookSide.Spread;
            dc.DrawRectangle(row.Side switch
            {
                OrderBookSide.Ask => AskBackground,
                OrderBookSide.Bid => BidBackground,
                _ => NeutralBackground
            }, null, rect);

            if (row.VolumeFraction > 0)
                dc.DrawRectangle(row.Side == OrderBookSide.Ask ? AskVolume : BidVolume, null,
                    new Rect(36, y + 1, Math.Max(0, ActualWidth - 36) * .5 * row.VolumeFraction, _height - 2));
            if (row.IsBest && ActualWidth > 1)
                dc.DrawRectangle(null, BestPen, new Rect(.5, y + .5, ActualWidth - 1, _height - 1));

            if (row.OwnOrderCount > 0)
            {
                dc.DrawRectangle(Brushes.DarkOrange, null, new Rect(0, y, 4, _height));
                Text(dc, $"●{row.OwnOrderCount}", 4, y, 36, Brushes.DarkOrange, true, dpi);
            }

            var brush = spread switch
            {
                true => Brushes.LightGray,
                false when row.HasDepth => Ink,
                _ => MutedInk
            };
            var price = row.Price.ToString(CultureInfo.InvariantCulture);
            var width = Math.Max((ActualWidth - 36) * .5, price.Length * _font * .57 + 12);
            var x = Math.Max(36, ActualWidth - width);
            if (pointer.X >= x && pointer.Y >= y && pointer.Y < y + _height &&
                _viewModel?.HoverPercent(row) is { } percent)
            {
                Text(dc, percent, x, y, ActualWidth - x, Brushes.Gold, true, dpi, true);
            }
            else
                Text(dc, price, x, y, ActualWidth - x, brush, row.IsBest, dpi, true);

            if (!spread && x > 50)
            {
                decimal? value = _viewModel?.VolumeCurrency == OrderBookVolumeCurrency.Quote ? row.Cost : row.Amount;
                Text(dc, row.HasDepth && value.HasValue ? OrderBookViewModel.Format(value.Value) : "—",
                    36, y, x - 36, brush, false, dpi);
            }
        }
    }

    /// <summary>Draws text in dc at x and y within width using brush, bold weight and dpi. Prices fit in full.</summary>
    private void Text(DrawingContext dc, string text, double x, double y, double width, Brush brush, bool bold, double dpi, bool price = false)
    {
        var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Consolas"), FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
            price ? Math.Max(1, Math.Min(_font, (width - 11) / (.57 * text.Length))) : _font, brush, dpi)
        {
            MaxTextWidth = Math.Max(1, width - 10),
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Right
        };
        dc.DrawText(formatted, new Point(x + 4, y + 1));
    }

    /// <summary>Shows price and trigger information for the last painted row under pointer event e.</summary>
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        InvalidateVisual();
        var position = e.GetPosition(this);
        ToolTip = PriceAt(position) is { } price ? _viewModel?.TriggerHint(price) : null;
    }

    /// <summary>Restores the numeric price when pointer event e leaves the ladder.</summary>
    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        InvalidateVisual();
    }

    /// <summary>Scrolls according to wheel event e after command routing.</summary>
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        _viewModel?.Scroll(Math.Sign(e.Delta) * 3);
        e.Handled = true;
    }

    /// <summary>Captures the rendered level before asynchronously selecting its price or placing a limit order.</summary>
    protected override async void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var position = e.GetPosition(this);
        if (Window.GetWindow(this) is Windows.OrderBookWindow window && (!window.AcceptPointer ||
            Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase or System.Windows.Controls.ComboBox))
        {
            Focus();
            e.Handled = true;
            return;
        }

        Focus();
        e.Handled = true;
        await ClickAtAsync(position, e.ClickCount);
    }

    /// <summary>Hit-tests all three columns against the last painted rows, excluding margins and unused space.</summary>
    internal async Task ClickAtAsync(Point position, int clickCount)
    {
        if (position.X < 0 || position.X >= ActualWidth || position.Y < 0 || position.Y >= ActualHeight)
        {
            return;
        }

        var index = (int)(position.Y / _height);

        if (index >= 0 && index < _rows.Count && _viewModel is { } viewModel)
        {
            var row = _rows[index];
            if (position.X < 36 && row.OwnOrderCount > 0)
            {
                OrdersRequested?.Invoke();
                return;
            }

            await viewModel.ClickLevelAsync(row, clickCount);
        }
    }

    private static Brush Frozen(string color)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(color)!;
        brush.Freeze();

        return brush;
    }

    private static Pen CreateBestPen()
    {
        var pen = new Pen(Frozen("#475569"), 1);
        pen.Freeze();

        return pen;
    }
}
