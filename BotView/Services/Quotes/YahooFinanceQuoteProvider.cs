using System.IO;
using System.Net.Http;
using System.Text.Json;
using BotView.Models;

namespace BotView.Services.Quotes;

/// <summary>Yahoo Finance chart adapter; provider-specific JSON stays here.</summary>
public sealed class YahooFinanceQuoteProvider : IQuoteProvider
{
    private readonly HttpClient _httpClient;

    /// <summary>Creates a Yahoo Finance quote provider.</summary>
    /// <param name="httpClient">The client used to send chart requests.</param>
    public YahooFinanceQuoteProvider(HttpClient httpClient) =>
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));

    /// <summary>Fetches the current quote and any available intraday bars.</summary>
    /// <param name="symbol">The Yahoo Finance symbol to look up.</param>
    /// <param name="cancellationToken">Cancels the request and response parsing.</param>
    public async Task<MarketQuote> GetQuoteAsync(string symbol, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);

        var url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(symbol)}?range=1d&interval=5m";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", "BotView/1.0");
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        var chart = ReadProperty(document.RootElement, "chart");
        var error = ReadProperty(chart, "error");

        if (error.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            var message = ReadString(error, "description") ?? ReadString(error, "code") ?? "Quote unavailable.";

            throw new InvalidDataException($"Yahoo Finance: {message}");
        }

        var results = ReadProperty(chart, "result");

        if (results.ValueKind != JsonValueKind.Array || results.GetArrayLength() == 0)
            throw new InvalidDataException("Yahoo Finance returned no quote data.");

        var result = results[0];
        var meta = ReadProperty(result, "meta");
        var priceJson = ReadProperty(meta, "regularMarketPrice");

        if (priceJson.ValueKind != JsonValueKind.Number || !priceJson.TryGetDecimal(out var price) || price <= 0)
            throw new InvalidDataException("Yahoo Finance returned an invalid price.");

        if (!TryReadTimestamp(ReadProperty(meta, "regularMarketTime"), out var asOf))
            throw new InvalidDataException("Yahoo Finance returned an invalid quote time.");

        decimal? previousClose = null;

        foreach (var field in new[] { "previousClose", "chartPreviousClose" })
        {
            if (meta.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetDecimal(out var close) && close > 0)
            {
                previousClose = close;
                break;
            }
        }

        return new MarketQuote(symbol, price, asOf, ReadBars(result), "Yahoo Finance", IsDelayed: true,
            PreviousClose: previousClose);
    }

    /// <summary>Reads intraday opens paired with their timestamps, skipping invalid or incomplete entries.</summary>
    /// <param name="result">The chart result that may contain intraday data.</param>
    private static IReadOnlyList<QuoteBar> ReadBars(JsonElement result)
    {
        var timestamps = ReadProperty(result, "timestamp");
        var indicators = ReadProperty(result, "indicators");
        var quotes = ReadProperty(indicators, "quote");

        if (timestamps.ValueKind != JsonValueKind.Array || quotes.ValueKind != JsonValueKind.Array ||
            quotes.GetArrayLength() == 0)
            return [];

        var opens = ReadProperty(quotes[0], "open");

        if (opens.ValueKind != JsonValueKind.Array)
            return [];

        var bars = new List<QuoteBar>();
        var count = Math.Min(timestamps.GetArrayLength(), opens.GetArrayLength());

        for (var i = 0; i < count; i++)
        {
            var open = opens[i];

            if (open.ValueKind == JsonValueKind.Number && open.TryGetDecimal(out var price) &&
                TryReadTimestamp(timestamps[i], out var time))
            {
                bars.Add(new QuoteBar(time, price));
            }
        }

        return bars;
    }

    /// <summary>Reads an object property or returns an undefined JSON element when it is absent.</summary>
    /// <param name="element">The JSON element that may contain the property.</param>
    /// <param name="name">The case-sensitive property name.</param>
    private static JsonElement ReadProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var property)
            ? property
            : default;

    /// <summary>Reads a nonblank string property.</summary>
    /// <param name="element">The JSON element that may contain the string.</param>
    /// <param name="name">The case-sensitive property name.</param>
    private static string? ReadString(JsonElement element, string name)
    {
        var property = ReadProperty(element, name);
        var value = property.ValueKind == JsonValueKind.String ? property.GetString() : null;

        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>Converts a JSON number in Unix seconds to a UTC timestamp when it is in range.</summary>
    /// <param name="element">The JSON value to convert.</param>
    /// <param name="timestamp">The converted timestamp on success.</param>
    private static bool TryReadTimestamp(JsonElement element, out DateTimeOffset timestamp)
    {
        timestamp = default;

        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out var seconds) ||
            seconds < DateTimeOffset.MinValue.ToUnixTimeSeconds() || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
            return false;

        timestamp = DateTimeOffset.FromUnixTimeSeconds(seconds);

        return true;
    }
}
