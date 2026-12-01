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
    public const double RowHeight = 22;
    private static readonly Brush AskBackground = Frozen("#FCE4E4");
    private static readonly Brush BidBackground = Frozen("#E1F4E6");
    private static readonly Brush NeutralBackground = Frozen("#111827");
    private static readonly Brush AskVolume = Frozen("#F2ABAB");
    private static readonly Brush BidVolume = Frozen("#92D7A4");
    private static readonly Brush Ink = Frozen("#172033");
    private static readonly Brush MutedInk = Frozen("#64748B");
    private static readonly Pen BestPen = CreateBestPen();
    private IReadOnlyList<OrderBookRow> _rows = [];
    private OrderBookViewModel? _viewModel;

    /// <summary>Returns only an actually painted row; margins and unloaded depth remain unknown.</summary>
    internal decimal? PriceAt(Point position)
    {
        var index = (int)(position.Y / RowHeight);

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
        _rows = _viewModel?.GetRows((int)(ActualHeight / RowHeight)) ?? [];
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        for (var i = 0; i < _rows.Count; i++)
        {
            var row = _rows[i];
            var y = i * RowHeight;
            var rect = new Rect(0, y, ActualWidth, RowHeight);
            var spread = row.Side == OrderBookSide.Spread;
            dc.DrawRectangle(row.Side switch
            {
                OrderBookSide.Ask => AskBackground,
                OrderBookSide.Bid => BidBackground,
                _ => NeutralBackground
            }, null, rect);

            if (row.VolumeFraction > 0)
                dc.DrawRectangle(row.Side == OrderBookSide.Ask ? AskVolume : BidVolume, null,
                    new Rect(0, y + 1, ActualWidth * row.VolumeFraction, RowHeight - 2));
            if (row.IsBest && ActualWidth > 1)
                dc.DrawRectangle(null, BestPen, new Rect(.5, y + .5, ActualWidth - 1, RowHeight - 1));

            if (row.OwnOrderCount > 0)
            {
                dc.DrawRectangle(Brushes.DarkOrange, null, new Rect(0, y, 4, RowHeight));
                Text(dc, $"●{row.OwnOrderCount}", 4, y, 36, Brushes.DarkOrange, true, dpi);
            }

            var brush = spread switch
            {
                true => Brushes.LightGray,
                false when row.HasDepth => Ink,
                _ => MutedInk
            };
            Text(dc, OrderBookViewModel.Format(row.Price), ActualWidth * .34, y, ActualWidth * .34, brush, row.IsBest, dpi);

            if (!spread)
            {
                Text(dc, row.HasDepth ? OrderBookViewModel.Format(row.Amount) : "—", 0, y, ActualWidth * .34, brush, false, dpi);
                Text(dc, row.HasDepth && row.Cost is { } cost ? OrderBookViewModel.Format(cost) : "—", ActualWidth * .68, y, ActualWidth * .32, brush, false, dpi);
            }
        }
    }

    private static void Text(DrawingContext dc, string text, double x, double y, double width, Brush brush, bool bold, double dpi)
    {
        var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Consolas"), FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
            12, brush, dpi)
        {
            MaxTextWidth = Math.Max(1, width - 10),
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Right
        };
        dc.DrawText(formatted, new Point(x + 4, y + 3));
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        _viewModel?.Scroll(Math.Sign(e.Delta) * 3);
        e.Handled = true;
    }

    /// <summary>Captures the rendered level before asynchronously selecting its price or placing a limit order.</summary>
    protected override async void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var position = e.GetPosition(this);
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

        var index = (int)(position.Y / RowHeight);

        if (index >= 0 && index < _rows.Count && _viewModel is { } viewModel)
        {
            var row = _rows[index];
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
