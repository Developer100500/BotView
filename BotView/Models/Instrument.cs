namespace BotView.Models;

/// <summary>Identifies a listing independently of the API used to read it.</summary>
/// <param name="Venue">Exchange on which the instrument is listed.</param>
/// <param name="Market">Market segment within the exchange.</param>
/// <param name="Board">Trading board, or an empty string when the venue has no board.</param>
/// <param name="SecurityId">Venue identifier of the security, pair or contract.</param>
public sealed record InstrumentKey(string Venue, string Market, string Board, string SecurityId);

/// <summary>Specifies what one unit of order quantity counts.</summary>
public enum QuantityUnit
{
    /// <summary>Units of the base asset of a currency pair.</summary>
    BaseAsset,
    /// <summary>Individual securities or other underlying units.</summary>
    Units,
    /// <summary>Trading lots, each containing a specified number of securities.</summary>
    Lots,
    /// <summary>Individual derivative contracts.</summary>
    Contracts
}

/// <summary>Specifies how a quoted price converts into money.</summary>
public enum PriceQuotation
{
    /// <summary>Currency amount per underlying unit.</summary>
    CurrencyPerUnit,
    /// <summary>Percentage of the current face value of a security.</summary>
    PercentOfFaceValue,
    /// <summary>Points converted using the monetary value of a price step.</summary>
    Points,
    /// <summary>Quotation requiring a provider-specific valuation formula.</summary>
    ProviderSpecific
}

/// <summary>Provider-supplied order limits. A null value means the provider has not reported that limit.</summary>
public sealed record OrderLimits
{
    /// <summary>Minimum increment in the instrument's order quantity unit.</summary>
    public decimal? QuantityStep { get; init; }

    /// <summary>Smallest accepted order quantity.</summary>
    public decimal? MinQuantity { get; init; }

    /// <summary>Largest accepted order quantity.</summary>
    public decimal? MaxQuantity { get; init; }

    /// <summary>Lowest accepted order price.</summary>
    public decimal? MinPrice { get; init; }

    /// <summary>Highest accepted order price.</summary>
    public decimal? MaxPrice { get; init; }

    /// <summary>Smallest accepted monetary order value.</summary>
    public decimal? MinNotional { get; init; }

    /// <summary>Largest accepted monetary order value.</summary>
    public decimal? MaxNotional { get; init; }
}

/// <summary>Listing metadata shared by every instrument, including partially loaded catalog entries.</summary>
public abstract record TradingInstrument
{
    /// <summary>Venue, market, board and security identifier of the listing.</summary>
    public required InstrumentKey Key { get; init; }

    /// <summary>Provider symbol, unique within one connection.</summary>
    public required string Symbol { get; init; }

    /// <summary>Display name of the listing.</summary>
    public required string Name { get; init; }

    /// <summary>Currency of the quote or bond nominal, if reported.</summary>
    public string? Currency { get; init; }

    /// <summary>Currency used for settlement and monetary valuation, if reported.</summary>
    public string? SettlementCurrency { get; init; }

    /// <summary>Minimum price increment, if the provider reports a fixed step.</summary>
    public decimal? PriceStep { get; init; }

    /// <summary>Reported order limits. MOEX lots and contracts implicitly require integer quantities.</summary>
    public OrderLimits? Limits { get; init; }

    /// <summary>Whether the listing may be quoted at zero or a negative price.</summary>
    public bool AllowNonPositivePrices { get; init; }

    /// <summary>Turnover of the current trading session, if available for catalog ranking.</summary>
    public decimal? DailyTurnover { get; init; }

    /// <summary>Unit in which order quantities are submitted.</summary>
    public abstract QuantityUnit QuantityUnit { get; }

    /// <summary>Convention used to quote prices for the listing.</summary>
    public abstract PriceQuotation PriceQuotation { get; }
}

/// <summary>A cash-market security traded in lots.</summary>
public abstract record SecurityInstrument : TradingInstrument
{
    /// <summary>Number of securities in one trading lot, if reported.</summary>
    public decimal? LotSize { get; init; }

    /// <summary>International securities identification number, if reported.</summary>
    public string? Isin { get; init; }

    /// <inheritdoc />
    public sealed override QuantityUnit QuantityUnit => QuantityUnit.Lots;
}

/// <summary>A share quoted in currency per security.</summary>
public sealed record StockInstrument : SecurityInstrument
{
    /// <inheritdoc />
    public override PriceQuotation PriceQuotation => PriceQuotation.CurrencyPerUnit;
}

/// <summary>A bond quoted as a percentage of its current face value.</summary>
public sealed record BondInstrument : SecurityInstrument
{
    /// <summary>Current outstanding nominal of one security, if reported.</summary>
    public decimal? FaceValue { get; init; }

    /// <summary>Accrued interest per security, if reported.</summary>
    public decimal? AccruedInterest { get; init; }

    /// <summary>Redemption date of the bond, if reported.</summary>
    public DateOnly? Maturity { get; init; }

    /// <inheritdoc />
    public override PriceQuotation PriceQuotation => PriceQuotation.PercentOfFaceValue;
}

/// <summary>Describes whether a futures contract expires.</summary>
public abstract record FutureTerm
{
    /// <summary>A confirmed contract without an expiration date.</summary>
    public sealed record Perpetual : FutureTerm;

    /// <summary>A contract known to expire.</summary>
    /// <param name="ExpiryDate">Reported expiration date, if available.</param>
    public sealed record Dated(DateOnly? ExpiryDate) : FutureTerm;

    /// <summary>A contract whose term has not been determined.</summary>
    public sealed record Unknown : FutureTerm;
}

/// <summary>Common metadata of listed futures contracts.</summary>
public abstract record FutureInstrument : TradingInstrument
{
    /// <summary>The known term of the contract, or the explicit unknown state.</summary>
    public required FutureTerm Term { get; init; }

    /// <inheritdoc />
    public sealed override QuantityUnit QuantityUnit => QuantityUnit.Contracts;
}

/// <summary>A traditional exchange future whose quoted points have a monetary tick value.</summary>
public sealed record TraditionalFutureInstrument : FutureInstrument
{
    /// <summary>Lot size reported by the provider for the catalog. Orders count contracts.</summary>
    public decimal? LotSize { get; init; }

    /// <summary>International securities identification number, if reported.</summary>
    public string? Isin { get; init; }

    /// <summary>Monetary value of one price step in the settlement currency, if reported.</summary>
    public decimal? TickValue { get; init; }

    /// <summary>Initial collateral required to open a buy, if reported.</summary>
    public Money? BuyCollateral { get; init; }

    /// <summary>Initial collateral required to open a sell, if reported.</summary>
    public Money? SellCollateral { get; init; }

    /// <inheritdoc />
    public override PriceQuotation PriceQuotation => PriceQuotation.Points;
}

/// <summary>A cryptocurrency pair traded for immediate settlement.</summary>
public sealed record CryptoSpotInstrument : TradingInstrument
{
    /// <summary>Asset purchased or sold in the pair, if reported.</summary>
    public string? BaseAsset { get; init; }

    /// <inheritdoc />
    public override QuantityUnit QuantityUnit => QuantityUnit.BaseAsset;

    /// <inheritdoc />
    public override PriceQuotation PriceQuotation => PriceQuotation.CurrencyPerUnit;
}

/// <summary>Describes the valuation convention reported for a cryptocurrency futures contract.</summary>
public enum CryptoContractKind
{
    /// <summary>The provider has not identified the contract as linear or inverse.</summary>
    Unknown,
    /// <summary>The contract uses a linear valuation formula.</summary>
    Linear,
    /// <summary>The contract uses an inverse valuation formula.</summary>
    Inverse
}

/// <summary>A cryptocurrency futures contract traded in contracts of a provider-defined size.</summary>
public sealed record CryptoFutureInstrument : FutureInstrument
{
    /// <summary>Base asset of the underlying pair, if reported.</summary>
    public string? BaseAsset { get; init; }

    /// <summary>Size of one contract in the provider's contract denomination, if reported.</summary>
    public decimal? ContractSize { get; init; }

    /// <summary>Whether the provider identifies the contract as linear or inverse.</summary>
    public CryptoContractKind ContractKind { get; init; }

    /// <inheritdoc />
    public override PriceQuotation PriceQuotation => ContractKind == CryptoContractKind.Linear
        ? PriceQuotation.CurrencyPerUnit
        : PriceQuotation.ProviderSpecific;
}
