namespace BotView.Models;

/// <summary>Maps the supported MOEX listings to market and unit conventions.</summary>
public static class MoexMarkets
{
    public static IReadOnlyDictionary<string, TradingMarket> Boards { get; } =
        new System.Collections.ObjectModel.ReadOnlyDictionary<string, TradingMarket>(
            new Dictionary<string, TradingMarket>(StringComparer.Ordinal)
            {
                ["TQBR"] = TradingMarket.MoexShares,
                ["TQOB"] = TradingMarket.MoexBonds,
                ["TQCB"] = TradingMarket.MoexBonds,
                ["SPBFUT"] = TradingMarket.MoexFutures
            });

    /// <summary>Checks whether market identifies a supported MOEX market.</summary>
    public static bool IsMoex(TradingMarket market) =>
        market is TradingMarket.MoexShares or TradingMarket.MoexBonds or TradingMarket.MoexFutures;

    /// <summary>Builds the full listing key for board and security, including noncatalog callback boards.</summary>
    public static InstrumentKey Key(string board, string security) => new("MOEX",
        Boards.GetValueOrDefault(board) switch
        {
            TradingMarket.MoexShares => "shares",
            TradingMarket.MoexBonds => "bonds",
            TradingMarket.MoexFutures => "futures",
            _ => ""
        }, board, security);

    /// <summary>Validates that key belongs to a supported class and the given account market.</summary>
    public static bool Matches(InstrumentKey key, TradingMarket market) =>
        !string.IsNullOrWhiteSpace(key.SecurityId) && Boards.TryGetValue(key.Board, out var actual) &&
        market == actual && Key(key.Board, key.SecurityId) == key;

    /// <summary>Matches a board in the delimited class list supplied by QUIK.</summary>
    public static bool HasBoard(string? classes, string board) =>
        classes is not null && classes.Split(['|', ',', ';', ' '], StringSplitOptions.RemoveEmptyEntries).Contains(board, StringComparer.Ordinal);
}
