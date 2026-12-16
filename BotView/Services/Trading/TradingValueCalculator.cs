using BotView.Models;

namespace BotView.Services.Trading;

/// <summary>Converts quote prices to monetary value, independently of cash required and futures margin.</summary>
public static class TradingValueCalculator
{
    /// <summary>Returns value in settlement currency or null if metadata is missing. Bond dirty value
    /// includes current face value and accrued interest per security; points use monetary tick value.
    /// ProviderSpecific (e.g. inverse/quanto) requires the adapter's valuation implementation.</summary>
    public static Money? Calculate(TradingInstrument instrument, decimal quantity, decimal price, bool includeAccruedInterest = true)
    {
        if (quantity < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(quantity));
        }

        try { return CalculateCore(instrument, quantity, price, includeAccruedInterest); }
        catch (OverflowException) { return null; }
    }

    /// <summary>Evaluates the instrument-specific formula; the public boundary treats overflow as unavailable value.</summary>
    private static Money? CalculateCore(TradingInstrument instrument, decimal quantity, decimal price, bool includeAccruedInterest)
    {
        var currency = instrument.SettlementCurrency ?? instrument.Currency;

        if (string.IsNullOrWhiteSpace(currency))
        {
            return null;
        }

        if (instrument.PriceQuotation is PriceQuotation.CurrencyPerUnit or PriceQuotation.PercentOfFaceValue &&
            !string.IsNullOrWhiteSpace(instrument.Currency) && currency != instrument.Currency)
        {
            // A different settlement currency requires an explicit provider FX conversion.
            return null;
        }

        decimal? value = instrument switch
        {
            CryptoSpotInstrument => price * quantity,
            StockInstrument { LotSize: > 0 and { } lotSize } => price * (quantity * lotSize),
            BondInstrument bond => CalculateBond(bond, quantity, price, includeAccruedInterest),
            TraditionalFutureInstrument { PriceStep: > 0 and { } step, TickValue: > 0 and { } tickValue } =>
                quantity * price / step * tickValue,
            CryptoFutureInstrument { ContractKind: CryptoContractKind.Linear, ContractSize: > 0 and { } contractSize } =>
                price * (quantity * contractSize),
            _ => null
        };

        return value.HasValue ? new Money(value.Value, currency) : null;
    }

    /// <summary>Values each security using current nominal and, when requested, accrued interest.</summary>
    private static decimal? CalculateBond(BondInstrument bond, decimal quantity, decimal price, bool includeAccruedInterest)
    {
        if (bond.LotSize is not (> 0 and { } lotSize) || bond.FaceValue is not (> 0 and { } faceValue) ||
            includeAccruedInterest && bond.AccruedInterest is null)
        {
            return null;
        }

        var securities = quantity * lotSize;
        var accrued = includeAccruedInterest ? bond.AccruedInterest.GetValueOrDefault() : 0m;

        return securities * (price * faceValue / 100m + accrued);
    }
}
