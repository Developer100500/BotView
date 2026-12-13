using BotView.Models;

namespace BotView.ViewModels;

public sealed record InstrumentCatalogRow(TradingInstrument Instrument)
{
    public string Ticker => Instrument.Key.SecurityId;

    public string Name => Instrument.Name;

    public string ClassCode => Instrument.Key.Board;
    public decimal? DailyTurnover => Instrument.DailyTurnover;

    public string Type => Instrument.Key.Market switch
    {
        "shares" => "Shares",
        "bonds" => "Bonds",
        "futures" => "Futures",
        _ => Instrument.Key.Market
    };

    public DateOnly? EndDate => Instrument.Maturity ?? Instrument.Expiry;

    public decimal? LotSize => Instrument.LotSize > 0 ? Instrument.LotSize : null;

    public decimal? PriceStep => Instrument.PriceStep;
}
