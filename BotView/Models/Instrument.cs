namespace BotView.Models;

/// <summary>Identifies a listing, independently of the API used to read it.</summary>
public sealed record InstrumentKey(string Venue, string Market, string Board, string SecurityId);

public enum QuantityUnit { BaseAsset, Units, Lots, Contracts }

public enum PriceQuotation { CurrencyPerUnit, PercentOfFaceValue, Points, ProviderSpecific }

/// <summary>Complete listing description. Symbol is unique within a provider connection; Key identifies
/// the actual listing. Null units, quotations and constraints mean unknown. FaceValue is the current
/// outstanding nominal; AccruedInterest is per security; TickValue is in SettlementCurrency.
/// QuantityStep/MinQuantity are not populated for MOEX lots/contracts: positive integers are implicit.</summary>
public sealed record TradingInstrument(
    /// <summary>Venue, market, board and security id of this financial instrument (stock, futures or bond).</summary>
    InstrumentKey Key,
    /// <summary>Provider symbol, unique within one connection.</summary>
    string Symbol,
    /// <summary>Display name of the listing.</summary>
    string Name,
    /// <summary>Currency in which the quoted price is denominated.</summary>
    string? Currency = null,
    /// <summary>Underlying units contained in one lot. One when the listing is not traded in lots.</summary>
    decimal LotSize = 1m,
    /// <summary>Minimum price increment. Unknown when null.</summary>
    decimal? PriceStep = null,
    /// <summary>Last trading date of an expiring contract.</summary>
    DateOnly? Expiry = null,
    /// <summary>What one order quantity counts: base asset, units, lots or contracts.</summary>
    QuantityUnit? QuantityUnit = null,
    /// <summary>How a quoted price converts into money.</summary>
    PriceQuotation? PriceQuotation = null,
    /// <summary>Minimum increment of an order quantity. Unknown when null.</summary>
    decimal? QuantityStep = null,
    /// <summary>Smallest accepted order quantity.</summary>
    decimal? MinQuantity = null,
    /// <summary>Largest accepted order quantity.</summary>
    decimal? MaxQuantity = null,
    /// <summary>Lowest accepted order price.</summary>
    decimal? MinPrice = null,
    /// <summary>Highest accepted order price.</summary>
    decimal? MaxPrice = null,
    /// <summary>Smallest accepted order value.</summary>
    decimal? MinNotional = null,
    /// <summary>Largest accepted order value.</summary>
    decimal? MaxNotional = null,
    /// <summary>Underlying units represented by one contract.</summary>
    decimal? ContractSize = null,
    /// <summary>Current outstanding nominal of one security.</summary>
    decimal? FaceValue = null,
    /// <summary>Accrued interest for one security.</summary>
    decimal? AccruedInterest = null,
    /// <summary>Money value of one price step, in SettlementCurrency.</summary>
    decimal? TickValue = null,
    /// <summary>Currency of calculated value and variation margin.</summary>
    string? SettlementCurrency = null,
    /// <summary>The listing may be quoted at zero or a negative price.</summary>
    bool AllowNonPositivePrices = false,
    /// <summary>International securities identification number.</summary>
    string? Isin = null,
    /// <summary>Redemption date of a bond or maturity date of a contract.</summary>
    DateOnly? Maturity = null,
    /// <summary>Initial margin required to open a buy.</summary>
    Money? BuyCollateral = null,
    /// <summary>Initial margin required to open a sell.</summary>
    Money? SellCollateral = null,
    /// <summary>Turnover of the current trading session, used to rank the catalog.</summary>
    decimal? DailyTurnover = null
);
