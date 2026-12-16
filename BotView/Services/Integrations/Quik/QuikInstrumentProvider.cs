using BotView.Configuration;
using BotView.Services;
using BotView.Models;

namespace BotView.Services.Integrations.Quik;

/// <summary>Read-only instrument catalog from one running QUIK terminal.</summary>
public sealed class QuikInstrumentProvider : IMarketDataProvider
{
    private readonly Lazy<QuikMarketDataProvider>? _candles;

    /// <summary>Loads candles for instrument and timeframe before a boundary using the current terminal.</summary>
    public Task<Candle[]> GetCandlesAsync(InstrumentKey instrument, string timeframe,
        DateTimeOffset? beforeExclusive, int limit, CancellationToken ct = default) =>
        _candles?.Value.GetCandlesAsync(instrument, timeframe, beforeExclusive, limit, ct)
            ?? throw new NotSupportedException("Свечи QUIK пока недоступны");

    /// <summary>Watches complete candle snapshots for instrument and timeframe on this terminal.</summary>
    public IAsyncEnumerable<CandleUpdate> WatchCandlesAsync(InstrumentKey instrument, string timeframe,
        CancellationToken ct = default) =>
        _candles?.Value.WatchCandlesAsync(instrument, timeframe, ct)
            ?? throw new NotSupportedException("Свечи QUIK пока недоступны");

    private readonly Func<IQuikCatalogClient> _clientFactory;
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private IQuikCatalogClient? _client;
    private int _disposed;

    /// <summary>Defers loading the default terminal configuration until QUIK is selected.</summary>
    public QuikInstrumentProvider() : this(() => QuikConnectionOptions.Load()) { }

    /// <summary>Uses the same terminal options for the catalog and chart.</summary>
    internal QuikInstrumentProvider(QuikConnectionOptions options) : this(() => options) { }

    /// <summary>Lets each data path acquire the requested terminal lazily through the shared pool.</summary>
    private QuikInstrumentProvider(Func<QuikConnectionOptions> options) : this(() => new QuikSharpCatalogClient(options()))
    {
        _candles = new Lazy<QuikMarketDataProvider>(() => new QuikMarketDataProvider(options()));
        Definition = new ExchangeDefinition("quik", "QUIK / MOEX", "", true,
            MarketCatalog.Timeframes.Select(t => t.Id).ToArray(), "quiksharp", "MOEX");
    }

    /// <summary>Builds a catalog-only provider with a substitute terminal client.</summary>
    internal QuikInstrumentProvider(Func<IQuikCatalogClient> clientFactory) => _clientFactory = clientFactory;

    public ExchangeDefinition Definition { get; } = new(
        "quik", "QUIK / MOEX", "", true, [], "quiksharp", "MOEX");

    /// <summary>Loads listing keys and native lots/contracts; unavailable financial valuation fields stay unknown.</summary>
    public async Task<IReadOnlyList<TradingInstrument>> GetInstrumentsAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        var token = linked.Token;
        await _loadGate.WaitAsync(token).ConfigureAwait(false);

        try
        {
            token.ThrowIfCancellationRequested();
            var client = _client ??= _clientFactory();

            if (!await client.IsConnectedAsync(token).ConfigureAwait(false))
                throw new InvalidOperationException("The QUIK terminal is not connected to the broker. Sign in to QUIK and click Refresh.");

            var classes = (await client.GetClassesAsync(token).ConfigureAwait(false))
                .Select(c => c.Trim()).ToHashSet(StringComparer.Ordinal);
            var instruments = new List<TradingInstrument>();

            foreach (var classCode in MoexMarkets.Boards.Keys)
            {
                if (!classes.Contains(classCode))
                    continue;

                var codes = (await client.GetSecuritiesAsync(classCode, token).ConfigureAwait(false))
                    .Select(c => c.Trim()).Where(c => c.Length > 0).Distinct(StringComparer.Ordinal);

                foreach (var batch in codes.Chunk(8))
                {
                    token.ThrowIfCancellationRequested();
                    var items = await Task.WhenAll(batch.Select(async code =>
                    {
                        var info = await client.GetSecurityAsync(classCode, code, token).ConfigureAwait(false);
                        var key = MoexMarkets.Key(classCode, code);

                        return MapInstrument(key, info);
                    })).ConfigureAwait(false);

                    instruments.AddRange(items);
                }
            }

            if (!await client.IsConnectedAsync(token).ConfigureAwait(false))
                throw new InvalidOperationException("The QUIK broker connection was lost while loading the catalog.");

            token.ThrowIfCancellationRequested();

            return instruments.OrderBy(i => i.Key.Market, StringComparer.Ordinal)
                .ThenBy(i => i.Key.SecurityId, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception ex)
        {
            await CloseClientAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            if (ex is TimeoutException)
                throw new TimeoutException("QUIK timed out. Check that QuikSharp.lua is running and verify the address and ports in quik.json.", ex);

            throw;
        }
        finally { _loadGate.Release(); }
    }

    /// <summary>Maps the listing metadata shared by the catalog and the live trading reader.</summary>
    internal static TradingInstrument MapInstrument(InstrumentKey key, QuikSecurityDescription info)
    {
        var symbol = $"{key.Board}:{key.SecurityId}";
        if (info.LotSize < 0 || !double.IsFinite(info.PriceStep) || info.PriceStep < 0)
        {
            throw new InvalidOperationException($"Invalid instrument description {symbol}.");
        }

        var name = key.SecurityId;
        if (!string.IsNullOrWhiteSpace(info.ShortName))
            name = info.ShortName.Trim();
        else if (!string.IsNullOrWhiteSpace(info.Name))
            name = info.Name.Trim();

        decimal? lotSize = info.LotSize > 0 ? info.LotSize : null;
        decimal? priceStep = info.PriceStep > 0 ? (decimal)info.PriceStep : null;

        return key.Market switch
        {
            "shares" => new StockInstrument
            {
                Key = key,
                Symbol = symbol,
                Name = name,
                PriceStep = priceStep,
                DailyTurnover = info.DailyTurnover,
                LotSize = lotSize,
                Isin = info.Isin
            },
            "bonds" => new BondInstrument
            {
                Key = key,
                Symbol = symbol,
                Name = name,
                PriceStep = priceStep,
                DailyTurnover = info.DailyTurnover,
                LotSize = lotSize,
                Isin = info.Isin,
                Maturity = info.Maturity
            },
            "futures" => new TraditionalFutureInstrument
            {
                Key = key,
                Symbol = symbol,
                Name = name,
                PriceStep = priceStep,
                DailyTurnover = info.DailyTurnover,
                LotSize = lotSize,
                Isin = info.Isin,
                Term = info.Maturity is { } date ? new FutureTerm.Dated(date) : new FutureTerm.Unknown()
            },
            _ => throw new NotSupportedException($"Unsupported QUIK market: {key.Market}.")
        };
    }

    /// <summary>Releases the current client so the next load can reconnect.</summary>
    private async ValueTask CloseClientAsync()
    {
        var client = _client;
        _client = null;

        if (client is not null)
            await client.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await _lifetime.CancelAsync().ConfigureAwait(false);
        await _loadGate.WaitAsync().ConfigureAwait(false);

        try { await CloseClientAsync().ConfigureAwait(false); }
        finally { _loadGate.Release(); }
    }
}
