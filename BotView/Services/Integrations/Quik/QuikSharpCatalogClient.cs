using System.Globalization;
using BotView.Configuration;
using QuikSharp;

namespace BotView.Services.Integrations.Quik;

// These transport details and QUIKSharp types never escape the adapter.
internal sealed record QuikSecurityDescription(string? ShortName, string? Name, int LotSize, double PriceStep,
    string? Isin = null, DateOnly? Maturity = null, decimal? DailyTurnover = null);

internal interface IQuikCatalogClient : IAsyncDisposable
{
    Task<bool> IsConnectedAsync(CancellationToken ct);

    Task<string[]> GetClassesAsync(CancellationToken ct);

    Task<string[]> GetSecuritiesAsync(string classCode, CancellationToken ct);

    Task<QuikSecurityDescription> GetSecurityAsync(string classCode, string code, CancellationToken ct);
}

internal sealed class QuikSharpCatalogClient : IQuikCatalogClient
{
    private readonly QuikConnectionPool.Lease _lease;
    private readonly TimeSpan _timeout;
    private int _disposed;

    internal QuikSharpCatalogClient(QuikConnectionOptions options)
    {
        options.Validate();
        _timeout = TimeSpan.FromSeconds(options.RequestTimeoutSeconds);
        _lease = QuikConnectionPool.Acquire(options);
    }

    public async Task<bool> IsConnectedAsync(CancellationToken ct) =>
        await (await _lease.GetAsync(ct)).Service.IsConnected((int)_timeout.TotalMilliseconds).WaitAsync(_timeout, ct);

    public async Task<string[]> GetClassesAsync(CancellationToken ct) =>
        await (await _lease.GetAsync(ct)).Class.GetClassesList().WaitAsync(_timeout, ct);

    public async Task<string[]> GetSecuritiesAsync(string classCode, CancellationToken ct) =>
        await (await _lease.GetAsync(ct)).Class.GetClassSecurities(classCode).WaitAsync(_timeout, ct);

    /// <summary>Reads listing metadata and daily turnover for the given QUIK class and security code, with cancellation.</summary>
    public async Task<QuikSecurityDescription> GetSecurityAsync(string classCode, string code, CancellationToken ct)
    {
        var client = await _lease.GetAsync(ct).ConfigureAwait(false);
        var info = await client.Class.GetSecurityInfo(classCode, code).WaitAsync(_timeout, ct).ConfigureAwait(false);

        if (info is null)
            throw new InvalidOperationException(
                $"QUIK did not return a description for {classCode}:{code}.Refresh the catalog again.");

        return new QuikSecurityDescription(info.ShortName, info.Name, info.LotSize, info.MinPriceStep,
            info.IsinCode, QuikTradingService.ParseDate(info.MatDate),
            await GetDailyTurnoverAsync(client, classCode, code, ct).ConfigureAwait(false));
    }

    /// <summary>Reads the optional daily cash turnover from the given terminal, class and security, with cancellation.</summary>
    private async Task<decimal?> GetDailyTurnoverAsync(QuikSharp.Quik client, string classCode, string code, CancellationToken ct)
    {
        try
        {
            var result = await client.Trading.GetParamEx2(classCode, code, "VALTODAY")
                .WaitAsync(_timeout, ct).ConfigureAwait(false);

            if (result?.ParamType is "1" or "2" &&
                decimal.TryParse(result.ParamValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
                value >= 0)
                return value;

            return null;
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await _lease.DisposeAsync().ConfigureAwait(false);
    }
}
