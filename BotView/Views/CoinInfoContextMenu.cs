using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using BotView.Models;

namespace BotView.Views;

internal static class CoinInfoContextMenu
{
    /// <summary>Builds the menu for the selected crypto symbol.</summary>
    public static ContextMenu? Create(FrameworkElement target, Action<string> openInfo,
            Action<string, TradingMarket> openOrderBook)
    {
        var pair = target.DataContext switch
        {
            TradingPairModel favorite => favorite.Symbol,
            MarketMover mover => mover.Symbol,
            string symbol => symbol,
            _ => null
        };

        if (string.IsNullOrWhiteSpace(pair))
            return null;

        var menu = CreateMenu(target);

        var info = new MenuItem { Header = "Info" };
        info.Click += (_, _) => openInfo(pair);
        menu.Items.Add(info);

        var spotOrderBook = new MenuItem { Header = "Spot order book" };
        spotOrderBook.Click += (_, _) => openOrderBook(pair, TradingMarket.CryptoSpot);
        menu.Items.Add(spotOrderBook);

        var futuresOrderBook = new MenuItem { Header = "Futures order book" };
        futuresOrderBook.Click += (_, _) => openOrderBook(pair, TradingMarket.UsdtFutures);
        menu.Items.Add(futuresOrderBook);

        return menu;
    }

    /// <summary>Offers the order book for the exact MOEX listing saved in the clicked row.</summary>
    public static ContextMenu? CreateQuikFavorite(FrameworkElement target, Action<string> openOrderBook)
    {
        if (target.DataContext is not TradingPairModel favorite || string.IsNullOrWhiteSpace(favorite.Symbol))
            return null;

        var symbol = favorite.Symbol;
        var menu = CreateMenu(target);
        var orderBook = new MenuItem { Header = "Стакан" };
        orderBook.Click += (_, _) => openOrderBook(symbol);
        menu.Items.Add(orderBook);

        return menu;
    }

    /// <summary>Creates a themed context menu positioned at the clicked row.</summary>
    private static ContextMenu CreateMenu(FrameworkElement target) => new ContextMenu
    {
        PlacementTarget = target,
        Placement = PlacementMode.MousePoint,
        Background = new SolidColorBrush(Color.FromRgb(24, 34, 53)),
        Foreground = Brushes.White,
        BorderBrush = new SolidColorBrush(Color.FromRgb(38, 52, 73))
    };
}
