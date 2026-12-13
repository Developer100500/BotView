using BotView.Services.Integrations.Quik;
using System.Collections.Concurrent;

namespace BotView.Services.Trading;

public sealed partial class TradingAccountSession
{
    private static readonly ConcurrentDictionary<(string Connection, string Route, InstrumentKey Key), SemaphoreSlim> QuikWrites = new();

    private sealed class MutationLease(SemaphoreSlim? gate) : IAsyncDisposable
    {
        /// <summary>Releases the listing's write gate when the current operation completes.</summary>
        public ValueTask DisposeAsync()
        {
            gate?.Release();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Serializes all QUIK writes for the same terminal account and exact listing across windows.</summary>
    private async ValueTask<MutationLease> EnterQuikMutationAsync(InstrumentKey key, CancellationToken ct)
    {
        if (!MoexMarkets.IsMoex(Account.Market))
            return new MutationLease(null);

        var gate = QuikWrites.GetOrAdd((Account.ConnectionId, Account.AccountId, key), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);

        return new MutationLease(gate);
    }

    /// <summary>Lists unresolved transaction records scoped to the QUIK listing.</summary>
    internal Task<QuikTransactionJournal.Entry[]> UnresolvedQuikAsync(InstrumentKey key, CancellationToken ct) =>
        _service is QuikTradingService quik ? quik.UnresolvedAsync(key, ct) : Task.FromResult<QuikTransactionJournal.Entry[]>([]);

    /// <summary>Commits the user's verification of these journal IDs for key under the write lock.</summary>
    internal async Task ResolveQuikAsync(InstrumentKey key, IReadOnlySet<Guid> ids, CancellationToken ct)
    {
        await using var mutation = await EnterQuikMutationAsync(key, ct).ConfigureAwait(false);

        if (_service is QuikTradingService quik)
            await quik.ResolveManuallyAsync(key, ids, ct).ConfigureAwait(false);
    }

    /// <summary>Waits for an actual terminal order state after sending a single cancellation of order.</summary>
    private async Task<OrderSnapshot> CancelQuikAndWaitAsync(OrderReference order, CancellationToken ct)
    {
        OrderSnapshot status = await _service.CancelOrderAsync(order, ct).ConfigureAwait(false);

        for (int attempt = 0; attempt < 12 && !Terminal(status.State); attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
            status = await _service.FetchOrderAsync(order, ct).ConfigureAwait(false);
        }

        return status;
    }

    /// <summary>Freezes the account listing, cancels selected categories, and optionally closes the reconciled net holding.</summary>
    private async Task<string> ExitQuikAsync(InstrumentKey key, BookCommand command, Func<string, bool> confirm, Func<bool> current)
    {
        if (!CanExecuteTrades)
            return "Торговля QUIK выключена.";

        var token = _stop.Token;
        bool flatten = command == BookCommand.Flatten;
        bool limits = command == BookCommand.CancelLimits;

        if (flatten && !await TakeOverHoldAsync(key, token).ConfigureAwait(false))
            return "Завершается удержание. Проверьте исполнение и остаток.";

        var open = await _service.FetchOpenOrdersAsync(key, token);
        var ids = open.Where(o => o.Reference.Instrument == key && !Terminal(o.State) &&
            (!limits || o.Type == OrderType.Limit && o.Reference.Category == OrderCategory.Regular))
            .Select(o => o.Reference).Distinct().ToArray();

        if (limits && (ids.Length == 0 || !confirm(string.Join(", ", ids.Select(o => o.ExchangeOrderId)))))
            return "Нет подтверждённых отмен.";

        await using var mutation = await EnterQuikMutationAsync(key, token).ConfigureAwait(false);

        if (!limits)
        {
            _rules.TryRemove(key, out _);
            _quikProtection.Remove(key);
            _quikLocalKeys.TryRemove(key, out _);
            _quikArmedAt.TryRemove(key, out _);
            _protectionStatus[key] = "";
        }

        var reported = new List<string>();
        foreach (var id in ids)
        {
            if (!current() || !CanExecuteTrades)
                return "Торговый счёт или разрешение изменились. Проверьте F6.";

            var existing = await _service.FetchOrderAsync(id, token).ConfigureAwait(false);

            if (!Terminal(existing.State))
            {
                var final = await CancelQuikAndWaitAsync(id, token).ConfigureAwait(false);
                if (!Terminal(final.State))
                    reported.Add($"Отмена {id.ExchangeOrderId} не подтверждена");
            }
        }

        var remaining = await _service.FetchOpenOrdersAsync(key, token).ConfigureAwait(false);
        reported.Add($"Активных заявок: {remaining.Count}");

        if (flatten && remaining.Count == 0 && reported.Count == 1 && current() && CanExecuteTrades)
        {
            var positions = await _service.FetchPositionsAsync(key, token).ConfigureAwait(false);
            var position = positions.SingleOrDefault(p => p.Instrument == key && p.Quantity > 0);

            if (position is not null)
            {
                var qty = decimal.Floor(Math.Min(position.Quantity, position.AvailableQuantity ?? position.Quantity));
                if (qty > 0)
                {
                    if (!current())
                        return "Счёт изменился. Проверьте F6.";

                    var side = position.Side == PositionSide.Long ? OrderSide.Sell : OrderSide.Buy;
                    var order = await _service.CreateMarketOrderAsync(new MarketOrderRequest(key, side, qty,
                        CloseNetPosition: true), token).ConfigureAwait(false);
                    for (int attempt = 0; attempt < 12 && !Terminal(order.State); attempt++)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
                        order = await _service.FetchOrderAsync(order.Reference, token).ConfigureAwait(false);
                    }

                    reported.Add($"Закрытие {order.Reference.ExchangeOrderId} · {order.State} · исполнено {order.FilledQuantity?.ToString() ?? "—"}");
                }

                var after = await _service.FetchPositionsAsync(key, token).ConfigureAwait(false);
                reported.Add($"Остаток позиции: {after.SingleOrDefault(p => p.Instrument == key)?.Quantity ?? 0}");
            }
            else reported.Add("Открытой позиции нет");
        }
        else if (flatten)
            reported.Add("Закрытие приостановлено до сверки заявок");

        return string.Join(" · ", reported);
    }
}
