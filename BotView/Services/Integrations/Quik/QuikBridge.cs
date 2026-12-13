using System.Globalization;
using NativeCandle = QuikSharp.DataStructures.Candle;

namespace BotView.Services.Integrations.Quik;

/// <summary>Calls BotView's versioned extension through QUIKSharp's typed requests.</summary>
internal static class QuikBridge
{
    /// <summary>Reads the broker-computed capacity for the proposed order and exact account route.</summary>
    internal static async Task<decimal> CapacityAsync(QuikSharp.Quik client, InstrumentKey key,
        QuikAccountOptions route, decimal price, OrderSide side, bool market, TimeSpan timeout, CancellationToken ct)
    {
        var input = CapacityParameter(key, route, price, side, market);
        if (input is null)
            return -1;

        try
        {
            var result = await client.Trading.GetParamEx2(key.Board, key.SecurityId, input)
                .WaitAsync(timeout, ct).ConfigureAwait(false);
            return ParseCapacity(result);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return -1; }
    }

    /// <summary>Distinguishes an actual capacity from the stock bridge's unknown-parameter placeholder.</summary>
    internal static decimal ParseCapacity(QuikSharp.DataStructures.ParamTable? result) =>
        result is { ParamType: "1" } && result.ParamImage == result.ParamValue &&
        decimal.TryParse(result.ParamValue, NumberStyles.Number, CultureInfo.InvariantCulture, out var lots) ? lots : -1;

    /// <summary>Encodes the market or limit risk check for the specified QUIK route and side.</summary>
    internal static string? CapacityParameter(InstrumentKey key, QuikAccountOptions route,
        decimal price, OrderSide side, bool market)
    {
        if (string.IsNullOrWhiteSpace(route.ClientCode) || !market && price <= 0 ||
            new[] { key.Board, key.SecurityId, route.ClientCode, route.TradeAccount }.Any(value => value.IndexOfAny(['|', '~']) >= 0))
            return null;

        var nativePrice = market ? 0m : price;

        return string.Join("~", "BV1", "CAPACITY", route.ClientCode, route.TradeAccount,
            nativePrice.ToString(CultureInfo.InvariantCulture), side == OrderSide.Buy ? "B" : "S", market ? "1" : "0");
    }

    /// <summary>Verifies the scripted extension before any candle request.</summary>
    internal static async Task VerifyVersionAsync(QuikSharp.Quik client, InstrumentKey key, TimeSpan timeout, CancellationToken ct)
    {
        var result = await client.Trading.GetParamEx2(key.Board, key.SecurityId, "BV1~VERSION")
            .WaitAsync(timeout, ct).ConfigureAwait(false);

        if (result?.ParamValue != "1")
            throw new NotSupportedException("Для свечей запустите BotViewQuik.lua из комплекта BotView.");
    }

    /// <summary>Reads a bounded native candle page before an optional exchange-local timestamp.</summary>
    internal static Task<List<NativeCandle>> CandlesAsync(QuikSharp.Quik client, InstrumentKey key, int interval,
        int count, DateTimeOffset? before, TimeSpan timeout, CancellationToken ct)
    {
        DateTimeOffset? localBefore = before.HasValue ? TimeZoneInfo.ConvertTime(before.Value, QuikMarketDataProvider.Moscow) : null;
        var tag = FormattableString.Invariant($"BV1~{key.Board}~{key.SecurityId}~{interval}~{localBefore:yyyyMMddHHmmss}");
        return client.Candles.GetCandles(tag, 0, 0, count).WaitAsync(timeout, ct);
    }

    /// <summary>Releases the native data source for key and interval after the last consumer.</summary>
    internal static Task ReleaseCandlesAsync(QuikSharp.Quik client, InstrumentKey key, int interval,
        TimeSpan timeout, CancellationToken ct) =>
        client.Trading.GetParamEx2(key.Board, key.SecurityId, FormattableString.Invariant($"BV1~RELEASE~{interval}"))
            .WaitAsync(timeout, ct);
}
