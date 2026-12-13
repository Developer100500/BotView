using System.Collections.Concurrent;

namespace BotView.Services.Trading;

public sealed partial class TradingAccountSession
{
    private sealed record QuikProtection(PositionSide Side, decimal Quantity, decimal? Stop, decimal? Profit,
        decimal? ProfitOffset, OrderReference? Order, bool Local, decimal? Best = null);
    private readonly Dictionary<InstrumentKey, QuikProtection> _quikProtection = [];
    private readonly ConcurrentDictionary<InstrumentKey, DateTimeOffset> _quikArmedAt = new();
    private readonly ConcurrentDictionary<OrderReference, DateTimeOffset> _quikEntries = new();

    /// <summary>Reports whether any local protection requires the application to remain running.</summary>
    internal bool HasLocalQuikProtection => _quikLocalKeys.Count > 0;
    private readonly ConcurrentDictionary<InstrumentKey, byte> _quikLocalKeys = new();

    /// <summary>Records a regular or conditional entry acknowledgement so automatic protection waits for its execution.</summary>
    private void TrackQuikEntry(OrderSnapshot order)
    {
        if (MoexMarkets.IsMoex(Account.Market) && order.Purpose != ConditionalPurpose.StopLoss &&
            order.Purpose != ConditionalPurpose.TakeProfit && order.Purpose != ConditionalPurpose.Bracket)
        {
            var now = DateTimeOffset.UtcNow;
            _quikEntries[order.Reference] = now;

            foreach (var old in _quikEntries.Where(e => now - e.Value > TimeSpan.FromDays(7)).Select(e => e.Key).ToArray())
                _quikEntries.TryRemove(old, out _);
        }
    }

    /// <summary>Reconciles published positions and keeps at most one server protection order for key.</summary>
    private async Task<string> ProtectQuikAsync(InstrumentKey key, (PositionSide? Leg, bool Profit, decimal Price)? manual)
    {
        if (!_rules.ContainsKey(key))
            return "Защита не активна";

        var ct = _stop.Token;
        await using var mutation = await EnterQuikMutationAsync(key, ct).ConfigureAwait(false);

        if (!CanExecuteTrades && _quikLocalKeys.ContainsKey(key))
            return StopQuikProtection(key, "Локальная защита приостановлена после потери торгового подключения.");

        if (!CanExecuteTrades || !_rules.TryGetValue(key, out var settings) || Holding(key))
            return _protectionStatus[key] = "Сопровождение QUIK приостановлено";

        try
        {
            _quikProtection.TryGetValue(key, out var previous);
            var positions = await _service.FetchPositionsAsync(key, ct).ConfigureAwait(false);
            var position = positions.SingleOrDefault(p => p.Instrument == key && p.Quantity > 0);
            var active = await _service.FetchOpenOrdersAsync(key, ct).ConfigureAwait(false);

            if (previous?.Order is { } known)
            {
                var native = active.SingleOrDefault(o => o.Reference == known);
                if (native is null)
                {
                    var terminal = await _service.FetchOrderAsync(known, ct).ConfigureAwait(false);
                    if (Terminal(terminal.State) && (terminal.LinkedOrder is null ||
                        Terminal((await _service.FetchOrderAsync(terminal.LinkedOrder, ct).ConfigureAwait(false)).State)))
                        _quikProtection.Remove(key);

                    return StopQuikProtection(key, "Серверная защита завершилась или изменилась. Сверьте позицию в F6.");
                }

                if (native.Quantity != previous.Quantity || native.Trigger != (previous.Profit ?? previous.Stop) ||
                    previous.Profit.HasValue && previous.Stop.HasValue && native.SecondaryTrigger != previous.Stop)
                    return StopQuikProtection(key, "Уровни защиты изменились в QUIK. Сверьте заявки в F6.");
            }

            if (position is null || (previous is not null && previous.Side != position.Side))
            {
                if (previous?.Order is { } obsolete)
                {
                    if ((await CancelQuikAndWaitAsync(obsolete, ct).ConfigureAwait(false)).State != OrderState.Canceled)
                        return StopQuikProtection(key, "Состояние прежней защиты требует сверки в F6.");
                }

                _quikProtection.Remove(key);
                _quikLocalKeys.TryRemove(key, out _);
                return _protectionStatus[key] = manual.HasValue ? "Нет открытой позиции для защиты." : "";
            }

            var side = position.Side == PositionSide.Long ? OrderSide.Sell : OrderSide.Buy;
            if (active.Any(o => o.Reference != previous?.Order && o.Side == side))
                return _protectionStatus[key] = "Есть встречные заявки. Проверьте F6 перед изменением защиты.";

            var fills = await _service.FetchMyTradesAsync(key, ct).ConfigureAwait(false);
            var armedSince = _quikArmedAt.GetValueOrDefault(key);
            var own = new HashSet<OrderReference>();
            foreach (var entry in _quikEntries.Where(e => e.Key.Instrument == key && e.Value >= armedSince))
            {
                if (entry.Key.Category == OrderCategory.Regular)
                    own.Add(entry.Key);
                else
                {
                    var triggered = await _service.FetchOrderAsync(entry.Key, ct).ConfigureAwait(false);
                    if (triggered.LinkedOrder is { } linked)
                        own.Add(linked);
                }
            }

            var ownFills = fills.Where(f => f.Side != side && own.Contains(f.Order)).ToArray();
            bool filledEntry = ownFills.Length != 0;

            if (manual is null && previous is null && !filledEntry)
                return _protectionStatus[key] = "";

            var metadata = await _service.FetchInstrumentAsync(key, ct).ConfigureAwait(false);
            var tick = metadata.PriceStep ?? throw new InvalidOperationException("Неизвестен шаг цены.");
            var last = await _service.FetchLastAsync(key, ct).ConfigureAwait(false);
            if (previous?.Local == true && _service is Integrations.Quik.QuikTradingService quik)
            {
                var fresh = await quik.FetchFreshLastAsync(key, ct).ConfigureAwait(false);
                if (fresh is null)
                    return _protectionStatus[key] = "Локальная защита ждёт свежую сделку QUIK.";
                last = fresh.Value;
            }
            bool isLong = position.Side == PositionSide.Long;
            var basis = position.AveragePrice ?? ownFills.AsEnumerable().OrderByDescending(f => f.ExecutedAt)
                .Select(f => (decimal?)f.Price).FirstOrDefault();

            decimal? stop = previous?.Stop ?? AutomaticLevel(settings.StopLoss, basis, tick, rising: !isLong);
            decimal? profit = previous?.Profit ?? AutomaticLevel(settings.TakeProfit, basis, tick, rising: isLong);

            if (manual is { Profit: true } target)
                profit = target.Price;
            if (manual is { Profit: false } risk)
                stop = risk.Price;

            if (stop is null && profit is null)
                return _protectionStatus[key] = "";

            if (settings.AllowLocalQuikProtection && stop.HasValue && settings.Trailing is { Enabled: true, Distance: > 0 } trailing)
            {
                var distance = Offset(last, trailing.Distance.Value, trailing.Unit, tick);
                var threshold = basis.GetValueOrDefault(last) * trailing.Activation / 100;
                if (distance >= tick && basis is { } entry && (isLong ? last - entry >= threshold : entry - last >= threshold))
                {
                    var candidate = Trail(position.Side, stop.Value, last, distance);
                    var step = trailing.Step is > 0 ? Offset(last, trailing.Step.Value, trailing.Unit, tick) : tick;
                    if (Math.Abs(candidate - stop.Value) >= step)
                        stop = candidate;
                }
            }

            stop = stop.HasValue ? _service.PriceToPrecision(key, stop.Value) : null;
            profit = profit.HasValue ? _service.PriceToPrecision(key, profit.Value) : null;
            var profitDistance = settings.ProfitTrailing is { Enabled: true, Distance: > 0 } trailProfit && profit.HasValue
                ? Offset(profit.Value, trailProfit.Distance.Value, trailProfit.Unit, tick) : tick;
            var profitOffset = Math.Max(tick, decimal.Ceiling(profitDistance / tick) * tick);
            var quantity = decimal.Floor(Math.Min(position.Quantity, position.AvailableQuantity ?? position.Quantity));

            if (quantity <= 0)
                return _protectionStatus[key] = "Нет целых доступных лотов для защиты.";

            if (previous?.Local == true)
            {
                if (manual is { Profit: true, Price: var takeAt } && (isLong ? takeAt <= last : takeAt >= last) ||
                    manual is { Profit: false, Price: var stopAt } && (isLong ? stopAt >= last : stopAt <= last))
                    return _protectionStatus[key] = "Неверная сторона цены локального уровня.";

                if (!settings.AllowLocalQuikProtection || quantity != previous.Quantity)
                    return StopQuikProtection(key, "Локальная защита приостановлена. Проверьте настройки и объём.");

                var best = previous.Best;
                if (profit is { } targetPrice && (best.HasValue || (isLong ? last >= targetPrice : last <= targetPrice)))
                    best = isLong ? Math.Max(best ?? last, last) : Math.Min(best ?? last, last);

                bool take = best.HasValue && (isLong ? last <= best - profitOffset : last >= best + profitOffset);
                bool hitStop = stop.HasValue && (isLong ? last <= stop : last >= stop);
                if (take || hitStop)
                {
                    await _service.CreateMarketOrderAsync(new MarketOrderRequest(key, side, quantity,
                        CloseNetPosition: true), ct).ConfigureAwait(false);
                    return StopQuikProtection(key, "Локальная защита отправила закрытие. Сверьте исполнение в F6.");
                }

                _quikProtection[key] = previous with { Stop = stop, Profit = profit, ProfitOffset = profitOffset, Best = best };
                return _protectionStatus[key] = "Защита · локальная";
            }

            if (previous is { Order: not null } unchanged && unchanged.Stop == stop && unchanged.Profit == profit &&
                unchanged.Quantity == quantity && unchanged.ProfitOffset == profitOffset)
                return _protectionStatus[key] = "Защита · QUIK";

            if (stop is <= 0 || profit is <= 0 ||
                stop.HasValue && (isLong ? stop >= last : stop <= last) ||
                profit.HasValue && (isLong ? profit <= last : profit >= last))
                return _protectionStatus[key] = "Уровни защиты должны быть по разные стороны текущей цены.";

            if (previous?.Order is { } old)
            {
                var canceled = await CancelQuikAndWaitAsync(old, ct).ConfigureAwait(false);
                if (canceled.State != OrderState.Canceled)
                    return StopQuikProtection(key, "Замена защиты приостановлена до подтверждения отмены.");

                _quikProtection.Remove(key);
            }

            if (!_rules.TryGetValue(key, out var current) || !ReferenceEquals(current, settings))
                return _protectionStatus[key] = "Настройки защиты изменились. Выполняется сверка.";

            var purpose = (stop, profit) switch
            {
                (not null, not null) => ConditionalPurpose.Bracket,
                (null, not null) => ConditionalPurpose.TakeProfit,
                _ => ConditionalPurpose.StopLoss
            };
            var request = new ConditionalOrderRequest(key, side, quantity, purpose, profit ?? stop!.Value,
                StopLossTrigger: purpose == ConditionalPurpose.Bracket ? stop : null,
                TrailOffset: profitOffset, ProtectiveSpread: tick);

            try
            {
                var order = await _service.CreateConditionalOrderAsync(request, ct).ConfigureAwait(false);
                _quikProtection[key] = new QuikProtection(position.Side, quantity, stop, profit, profitOffset, order.Reference, false);
                return _protectionStatus[key] = "Защита · QUIK";
            }
            catch (TradingServiceException ex) when (ex.Error.Code == "TransactionRejected" && settings.AllowLocalQuikProtection)
            {
                _quikProtection[key] = new QuikProtection(position.Side, quantity, stop, profit, profitOffset, null, true);
                _quikLocalKeys[key] = 0;
                return _protectionStatus[key] = "Защита · локальная. Требуется работающий BotView.";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return StopQuikProtection(key, $"Защита не подтверждена. {TradingErrorText.FromException(ex)}");
        }
    }

    /// <summary>Calculates an automatic level from a known position entry price, rule and tick.</summary>
    private static decimal? AutomaticLevel(ProtectionSettings rule, decimal? basis, decimal tick, bool rising) =>
        rule is { Enabled: true, Placement: ProtectionPlacement.Automatic, Distance: > 0 } && basis is > 0
            ? basis.Value + (rising ? 1 : -1) * Offset(basis.Value, rule.Distance.Value, rule.Unit, tick) : null;

    /// <summary>Disarms automation for key and exposes the reason without canceling a native order.</summary>
    private string StopQuikProtection(InstrumentKey key, string reason)
    {
        _rules.TryRemove(key, out _);
        _quikArmedAt.TryRemove(key, out _);
        if (_quikLocalKeys.TryRemove(key, out _))
            _quikProtection.Remove(key);
        return _protectionStatus[key] = reason;
    }
}
