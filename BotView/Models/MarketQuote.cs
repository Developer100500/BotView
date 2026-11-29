namespace BotView.Models;

/// <summary>An intraday bar start and its opening price.</summary>
/// <param name="Start">The start time of the bar's trading interval.</param>
/// <param name="Open">The opening price for that interval.</param>
public sealed record QuoteBar(DateTimeOffset Start, decimal Open);

/// <summary>Current quote and intraday bars, independent of the quote provider.</summary>
/// <param name="Symbol">The market symbol used to request the quote.</param>
/// <param name="LastPrice">The latest price reported by the data source.</param>
/// <param name="AsOf">The timestamp associated with the latest price.</param>
/// <param name="Bars">The available intraday bars. The list can be empty.</param>
/// <param name="Source">The display name of the quote source.</param>
/// <param name="IsDelayed">Whether the source supplies delayed market data.</param>
/// <param name="PreviousClose">The previous trading session's closing price, if available.</param>
public sealed record MarketQuote(
    string Symbol,
    decimal LastPrice,
    DateTimeOffset AsOf,
    IReadOnlyList<QuoteBar> Bars,
    string Source,
    bool IsDelayed = false,
    decimal? PreviousClose = null);

/// <summary>Price movement measured from an explicitly chosen reference price.</summary>
/// <param name="ReferencePrice">The baseline price for calculating the change.</param>
/// <param name="LastPrice">The latest price being compared with the baseline.</param>
/// <param name="AsOf">The timestamp associated with the latest price.</param>
public sealed record PriceMovement(decimal ReferencePrice, decimal LastPrice, DateTimeOffset AsOf)
{
    /// <summary>The signed difference between the latest and reference prices, in price points.</summary>
    public decimal ChangePoints => LastPrice - ReferencePrice;

    /// <summary>The signed price change as a percentage of the reference price.</summary>
    public decimal ChangePercent => ChangePoints / ReferencePrice * 100m;
}
