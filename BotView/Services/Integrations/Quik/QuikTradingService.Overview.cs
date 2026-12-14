namespace BotView.Services.Integrations.Quik;

public sealed partial class QuikTradingService
{
    /// <summary>Reads open terminal orders, including orders entered outside BotView.</summary>
    async Task<IReadOnlyList<OrderSnapshot>> IAccountOverviewSource.FetchAccountOrdersAsync(CancellationToken ct)
    {
        var profile = RequireProfile();
        var route = profile.Quik!;
        var client = await ClientAsync(ct).ConfigureAwait(false);
        var boards = await ReadOverviewBoardsAsync(client, profile, ct).ConfigureAwait(false);
        var started = _orderEvents.Version;
        var orders = await client.Orders.GetOrders().WaitAsync(_timeout, ct).ConfigureAwait(false);
        var stops = await client.StopOrders.GetStopOrders().WaitAsync(_timeout, ct).ConfigureAwait(false);

        if (boards.Values.Any(uniqueFirm => !uniqueFirm))
            throw new TradingServiceException(new TradingError("QuikAccountAmbiguous",
                "QUIK: невозможно однозначно определить фирму условных заявок."));

        var snapshot = orders.Where(o => boards.ContainsKey(o.ClassCode) && Matches(route, o.FirmId, o.Account, o.ClientCode))
            .Select(o => MapOrder(o, Key(o.ClassCode, o.SecCode)))
            .Concat(stops.Where(s => boards.ContainsKey(s.ClassCode) && s.Account == route.TradeAccount && s.ClientCode == route.ClientCode)
                .Select(s => MapStop(s, Key(s.ClassCode, s.SecCode))));

        return _orderEvents.Merge(route, reference => boards.ContainsKey(reference.Instrument.Board), snapshot, started)
            .Where(order => !TradingAccountSession.Terminal(order.State)).ToArray();
    }

    /// <summary>Reads native holdings for the selected account and limit, including instruments without open charts.</summary>
    async Task<IReadOnlyList<PositionSnapshot>> IAccountOverviewSource.FetchAccountPositionsAsync(CancellationToken ct)
    {
        var profile = RequireProfile();
        var route = profile.Quik!;
        var client = await ClientAsync(ct).ConfigureAwait(false);
        var boards = await ReadOverviewBoardsAsync(client, profile, ct).ConfigureAwait(false);

        if (profile.Market == TradingMarket.MoexFutures)
            return await QuikBridge.FuturesPositionsAsync(client, route, _timeout, ct).ConfigureAwait(false);

        var holdings = await client.Trading.GetDepoLimits().WaitAsync(_timeout, ct).ConfigureAwait(false);
        var selected = holdings.Where(h => h.CurrentBalance != 0 && h.LimitKindInt == route.LimitKind &&
            Matches(route, h.FirmId, h.TrdAccId, h.ClientCode)).ToArray();
        if (selected.Length == 0)
            return [];

        var listings = new Dictionary<string, InstrumentKey>(StringComparer.Ordinal);
        foreach (var board in boards.Keys)
        {
            var codes = await client.Class.GetClassSecurities(board).WaitAsync(_timeout, ct).ConfigureAwait(false);
            foreach (var code in codes)
            {
                var security = code.Trim();
                if (security.Length > 0)
                    listings.TryAdd(security, Key(board, security));
            }
        }

        return selected.Where(h => listings.ContainsKey(h.SecCode)).Select(h =>
        {
            var key = listings[h.SecCode];
            var isLong = h.CurrentBalance > 0;
            var side = isLong ? PositionSide.Long : PositionSide.Short;
            var quantity = Math.Abs((decimal)h.CurrentBalance);
            var locked = isLong ? h.LockedSell : h.LockedBuy;
            decimal? average = profile.Market == TradingMarket.MoexShares && h.AweragePositionPrice > 0
                ? (decimal)h.AweragePositionPrice : null;

            return new PositionSnapshot(key, side, quantity, QuantityUnit.Units, average,
                Hedged: false, AvailableQuantity: Math.Max(0, quantity - locked));
        }).ToArray();
    }

    /// <summary>Validates supported boards and identifies where stop orders have an unambiguous firm.</summary>
    private async Task<Dictionary<string, bool>> ReadOverviewBoardsAsync(QuikSharp.Quik client,
        TradingAccountProfile profile, CancellationToken ct)
    {
        var route = profile.Quik!;
        if (!await ConnectedAsync(ct).ConfigureAwait(false))
            throw new TradingServiceException(new TradingError("QuikBrokerDisconnected", "QUIK не подключён к брокеру."));

        var accounts = await client.Class.GetTradeAccounts().WaitAsync(_timeout, ct).ConfigureAwait(false);
        var matchingAccount = accounts.Where(account => account.TrdaccId == route.TradeAccount).ToArray();
        var result = new Dictionary<string, bool>(StringComparer.Ordinal);

        foreach (var entry in MoexMarkets.Boards.Where(entry => entry.Value == profile.Market))
        {
            var firms = matchingAccount.Where(account => MoexMarkets.HasBoard(account.ClassCodes, entry.Key))
                .Select(account => account.Firmid).Distinct().ToArray();
            if (firms.Contains(route.FirmId))
                result.Add(entry.Key, firms.Length == 1);
        }

        if (result.Count == 0)
            throw new TradingServiceException(new TradingError("QuikAccountMissing",
                "QUIK не вернул выбранный торговый счёт для этого класса инструментов."));

        return result;
    }
}
