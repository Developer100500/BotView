namespace BotView.Services.Trading;

/// <summary>Reads all positions and open orders for one bound trading profile.</summary>
internal interface IAccountOverviewSource
{
    Task<IReadOnlyList<PositionSnapshot>> FetchAccountPositionsAsync(CancellationToken ct);
    Task<IReadOnlyList<OrderSnapshot>> FetchAccountOrdersAsync(CancellationToken ct);
}

internal sealed record AccountOverviewSection<T>(T? Data, string? Error) where T : class;

internal sealed record AccountOverviewSnapshot(
    AccountOverviewSection<AccountSnapshot> Balance,
    AccountOverviewSection<IReadOnlyList<PositionSnapshot>> Positions,
    AccountOverviewSection<IReadOnlyList<OrderSnapshot>> Orders);

public sealed partial class TradingAccountSession
{
    /// <summary>Reads the account independently of any instruments tracked by trading windows.</summary>
    internal async Task<AccountOverviewSnapshot> ReadOverviewAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        var token = linked.Token;
        var balance = ReadOverviewSectionAsync(_service.FetchBalanceAsync, token);

        if (_service is not IAccountOverviewSource overview)
        {
            const string unavailable = "Этот источник не поддерживает сводку по всему счёту.";
            return new AccountOverviewSnapshot(await balance.ConfigureAwait(false),
                new AccountOverviewSection<IReadOnlyList<PositionSnapshot>>(null, unavailable),
                new AccountOverviewSection<IReadOnlyList<OrderSnapshot>>(null, unavailable));
        }

        var positions = ReadOverviewSectionAsync(overview.FetchAccountPositionsAsync, token);
        var orders = ReadOverviewSectionAsync(overview.FetchAccountOrdersAsync, token);
        await Task.WhenAll(balance, positions, orders).ConfigureAwait(false);

        return new AccountOverviewSnapshot(await balance.ConfigureAwait(false), await positions.ConfigureAwait(false),
            await orders.ConfigureAwait(false));
    }

    /// <summary>Reports a failed section while allowing the other sections to update.</summary>
    private static async Task<AccountOverviewSection<T>> ReadOverviewSectionAsync<T>(
        Func<CancellationToken, Task<T>> read, CancellationToken ct) where T : class
    {
        try
        {
            var data = await read(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            return new AccountOverviewSection<T>(data, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new AccountOverviewSection<T>(null, TradingErrorText.FromException(ex));
        }
    }
}
