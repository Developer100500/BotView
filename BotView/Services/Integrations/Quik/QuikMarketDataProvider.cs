using System.Runtime.CompilerServices;
using BotView.Configuration;
using NativeCandle = QuikSharp.DataStructures.Candle;

namespace BotView.Services.Integrations.Quik;

/// <summary>Reads paged and live candle snapshots using bounded QUIK Lua data-source requests.</summary>
internal sealed class QuikMarketDataProvider(QuikConnectionOptions options)
{
    private static readonly IReadOnlyDictionary<string, QuikSharp.DataStructures.CandleInterval> Intervals =
        new Dictionary<string, QuikSharp.DataStructures.CandleInterval>
        {
            ["1m"] = QuikSharp.DataStructures.CandleInterval.M1, ["5m"] = QuikSharp.DataStructures.CandleInterval.M5,
            ["15m"] = QuikSharp.DataStructures.CandleInterval.M15, ["30m"] = QuikSharp.DataStructures.CandleInterval.M30,
            ["1h"] = QuikSharp.DataStructures.CandleInterval.H1, ["4h"] = QuikSharp.DataStructures.CandleInterval.H4,
            ["1d"] = QuikSharp.DataStructures.CandleInterval.D1, ["1w"] = QuikSharp.DataStructures.CandleInterval.W1
        };
    internal static TimeZoneInfo Moscow { get; } = TimeZoneInfo.FindSystemTimeZoneById("Russian Standard Time");
    private readonly TimeSpan _timeout = TimeSpan.FromSeconds(options.RequestTimeoutSeconds);

    /// <summary>Loads up to limit historical bars in ascending UTC order for the selected listing.</summary>
    internal async Task<Candle[]> GetCandlesAsync(InstrumentKey key, string timeframe, DateTimeOffset? before,
        int limit, CancellationToken ct)
    {
        var interval = NativeInterval(key, timeframe);
        await using var lease = QuikConnectionPool.Acquire(options);
        var client = await lease.GetAsync(ct).ConfigureAwait(false);
        await QuikBridge.VerifyVersionAsync(client, key, _timeout, ct).ConfigureAwait(false);
        var result = new List<Candle>();

        while (result.Count < limit)
        {
            var count = Math.Min(512, limit - result.Count);
            var batch = await ReadPageAsync(client, key, interval, count, before, ct).ConfigureAwait(false);

            if (batch.Length == 0)
            {
                if (before is null && result.Count == 0)
                {
                    for (int attempt = 0; attempt < 4 && batch.Length == 0; attempt++)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
                        batch = await ReadPageAsync(client, key, interval, count, before, ct).ConfigureAwait(false);
                    }
                }

                if (batch.Length == 0)
                    break;
            }

            result.AddRange(batch);
            before = batch[0].OpenTimeUtc;
            if (batch.Length < count)
                break;
        }

        return result.DistinctBy(c => c.Timestamp).OrderBy(c => c.Timestamp).ToArray();
    }

    /// <summary>Polls revisions and completed bars for the shared subscription until ct is canceled.</summary>
    internal async IAsyncEnumerable<CandleUpdate> WatchCandlesAsync(InstrumentKey key, string timeframe,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var interval = NativeInterval(key, timeframe);
        await using var lease = QuikConnectionPool.Acquire(options);
        var client = await lease.GetAsync(ct).ConfigureAwait(false);
        await QuikBridge.VerifyVersionAsync(client, key, _timeout, ct).ConfigureAwait(false);
        Candle? prior = null;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!await client.Service.IsConnected((int)_timeout.TotalMilliseconds).WaitAsync(_timeout, ct).ConfigureAwait(false))
                    throw new InvalidOperationException("QUIK не подключён к брокеру.");

                var bars = await ReadPageAsync(client, key, interval, 128, null, ct).ConfigureAwait(false);
                if (bars.Length > 0)
                {
                    if (prior is { } previous)
                    {
                        foreach (var closed in bars.Where(c => c.Timestamp >= previous.Timestamp && c.Timestamp < bars[^1].Timestamp))
                            yield return new CandleUpdate(closed, true);
                    }

                    if (prior != bars[^1])
                        yield return new CandleUpdate(bars[^1], false);

                    prior = bars[^1];
                }

                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            try { await QuikBridge.ReleaseCandlesAsync(client, key, interval, _timeout, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
        }
    }

    /// <summary>Validates the full listing and resolves a supported interval to a QUIK interval code.</summary>
    private static int NativeInterval(InstrumentKey key, string timeframe)
    {
        if (!MoexMarkets.Boards.TryGetValue(key.Board, out var market) || !MoexMarkets.Matches(key, market) ||
            string.IsNullOrWhiteSpace(key.SecurityId) || key.SecurityId.IndexOfAny(['~', '|', ':']) >= 0)
            throw new ArgumentException("Неверный инструмент QUIK.");

        return Intervals.TryGetValue(timeframe, out var interval)
            ? (int)interval : throw new NotSupportedException("Таймфрейм QUIK не поддерживается.");
    }

    /// <summary>Reads one native page and normalizes timestamps, order and the exclusive boundary.</summary>
    private async Task<Candle[]> ReadPageAsync(QuikSharp.Quik client, InstrumentKey key, int interval,
        int count, DateTimeOffset? before, CancellationToken ct)
    {
        var rows = await QuikBridge.CandlesAsync(client, key, interval, count, before, _timeout, ct).ConfigureAwait(false);

        return (rows ?? []).Where(c => c.Datetime is { year: >= 1992 })
            .Select(MapCandle).Where(c => before is null || c.OpenTimeUtc < before)
            .DistinctBy(c => c.Timestamp).OrderBy(c => c.Timestamp).ToArray();
    }

    /// <summary>Converts a QUIK bar's Moscow exchange timestamp to UTC milliseconds.</summary>
    internal static Candle MapCandle(NativeCandle row)
    {
        var date = row.Datetime;
        var local = new DateTime(date.year, date.month, date.day, date.hour, date.min, date.sec, DateTimeKind.Unspecified);
        var utc = TimeZoneInfo.ConvertTimeToUtc(local, Moscow);

        return new Candle
        {
            Timestamp = new DateTimeOffset(utc).ToUnixTimeMilliseconds(), Open = (double)row.Open, High = (double)row.High,
            Low = (double)row.Low, Close = (double)row.Close, Volume = row.Volume
        };
    }
}
