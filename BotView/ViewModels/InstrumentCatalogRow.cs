using BotView.Models;

namespace BotView.ViewModels;

public sealed record InstrumentCatalogRow(TradingInstrument Instrument)
{
    public string Ticker => Instrument.Key.SecurityId;

    public string Name => Instrument.Name;

    public string ClassCode => Instrument.Key.Board;
    public decimal? DailyTurnover => Instrument.DailyTurnover;

    public string Type => Instrument switch
    {
        StockInstrument => "Shares",
        BondInstrument => "Bonds",
        FutureInstrument => "Futures",
        _ => Instrument.Key.Market
    };

    public DateOnly? EndDate => Instrument switch
    {
        BondInstrument bond => bond.Maturity,
        FutureInstrument { Term: FutureTerm.Dated dated } => dated.ExpiryDate,
        _ => null
    };

    public decimal? LotSize => Instrument switch
    {
        SecurityInstrument security => security.LotSize,
        TraditionalFutureInstrument future => future.LotSize,
        _ => null
    };

    public string? Isin => Instrument switch
    {
        SecurityInstrument security => security.Isin,
        TraditionalFutureInstrument future => future.Isin,
        _ => null
    };

    public decimal? PriceStep => Instrument.PriceStep;
}
