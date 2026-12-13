namespace BotView.Services.Trading;

public sealed partial class TradingAccountSession
{
    private sealed record Level(decimal Price, decimal Quantity, OrderReference? Order, decimal? Best = null);
    private readonly SemaphoreSlim _protectionGate = new SemaphoreSlim(1, 1);
    private readonly Dictionary<(InstrumentKey Key, PositionSide Leg, bool Profit), Level> _levels = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<InstrumentKey, InstrumentCommandSettings> _rules = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<InstrumentKey, string> _protectionStatus = new();

    /// <summary>Returns the last confirmed or uncertain protection state for key.</summary>
    internal string ProtectionStatus(InstrumentKey key) => _protectionStatus.GetValueOrDefault(key, "");

    /// <summary>Arms the automatic rules in settings for this session and listing key.</summary>
    internal void ArmProtection(InstrumentKey key, InstrumentCommandSettings settings)
    {
        if (Capabilities(key).HasFlag(TradingCapabilities.ServerProtection) && CanExecuteTrades && Hedged.HasValue)
        {
            if (MoexMarkets.IsMoex(Account.Market))
                _quikArmedAt.TryAdd(key, DateTimeOffset.UtcNow);

            _rules[key] = settings.Copy();
        }
    }

    /// <summary>Prevents automatic entry on future positions for key while keeping existing protection managed.</summary>
    internal void DisarmAutomatic(InstrumentKey key)
    {
        if (_rules.TryGetValue(key, out var settings))
        {
            _rules.TryUpdate(key, settings with
            {
                TakeProfit = settings.TakeProfit with { Enabled = false },
                StopLoss = settings.StopLoss with { Enabled = false }
            }, settings);
        }
    }

    /// <summary>Calculates a positive offset from price using distance in unit and the instrument tick.</summary>
    internal static decimal Offset(decimal price, decimal distance, DistanceUnit unit, decimal tick) =>
        unit == DistanceUnit.Ticks ? distance * tick : price * distance / 100;

    /// <summary>Computes a monotonic stop for leg from prior stop, latest price and positive distance.</summary>
    internal static decimal Trail(PositionSide leg, decimal prior, decimal price, decimal distance) =>
        leg == PositionSide.Long ? Math.Max(prior, price - distance) : Math.Min(prior, price + distance);

    /// <summary>Reconciles key with exchange positions and orders, optionally replacing manual leg, kind and price.</summary>
    internal async Task<string> ProtectAsync(InstrumentKey key, (PositionSide? Leg, bool Profit, decimal Price)? manual = null)
    {
        if (MoexMarkets.IsMoex(Account.Market))
            return await ProtectQuikAsync(key, manual).ConfigureAwait(false);

        if (!_rules.ContainsKey(key))
            return "Защита не активна";

        var token = _stop.Token;
        await _protectionGate.WaitAsync(token).ConfigureAwait(false);

        bool writing = false;

        try
        {
            if (!_rules.TryGetValue(key, out var settings))
                return "Сопровождение остановлено";

            var positions = (await _service.FetchPositionsAsync(key, token).ConfigureAwait(false))
                .Where(p => p.Instrument == key && p.Quantity > 0).ToArray();

            if (manual is { } edit && positions.Count(p => edit.Leg == null || p.Side == edit.Leg) != 1)
                return "Выберите открытую сторону позиции";

            var active = (await _service.FetchOpenOrdersAsync(key, token).ConfigureAwait(false))
                .Where(o => o.Reference.Instrument == key && !Terminal(o.State)).ToArray();

            foreach (var id in _levels.Keys.Where(i => i.Key == key && positions.All(p => p.Side != i.Leg)).ToArray())
            {
                if (_levels[id].Order is { } stale && active.Any(o => o.Reference == stale))
                {
                    writing = true;
                    var removed = await CancelOrderAsync(stale, token).ConfigureAwait(false);

                    if (removed.State != OrderState.Canceled)
                        throw new InvalidOperationException("Отмена защиты не подтверждена.");

                    writing = false;
                }

                _levels.Remove(id);
            }

            if (positions.Length == 0)
            {
                if (!settings.StopLoss.Enabled && !settings.TakeProfit.Enabled)
                    _rules.TryRemove(new KeyValuePair<InstrumentKey, InstrumentCommandSettings>(key, settings));

                return _protectionStatus[key] = "";
            }

            var last = await _service.FetchLastAsync(key, token).ConfigureAwait(false);
            var tick = (await _service.FetchInstrumentAsync(key, token).ConfigureAwait(false)).PriceStep;

            if (tick is not > 0 || last <= 0)
                return _protectionStatus[key] = "Нет цены или шага защиты";

            foreach (var position in positions)
            foreach (var profit in new[] { false, true })
            {
                var leg = position.Side;
                var id = (key, leg, profit);
                var rule = profit ? settings.TakeProfit : settings.StopLoss;
                var trailing = profit ? settings.ProfitTrailing : settings.Trailing;
                bool isLong = leg == PositionSide.Long;
                bool rising = isLong == profit;
                var side = isLong ? OrderSide.Sell : OrderSide.Buy;
                _levels.TryGetValue(id, out var prior);

                if (manual is { } change && (change.Profit != profit || change.Leg != null && change.Leg != leg))
                    continue;

                if (prior is null && manual is null &&
                    (!rule.Enabled || rule.Placement != ProtectionPlacement.Automatic || position.AveragePrice is null))
                    continue;

                var matching = active.Where(o => o.Side == side && o.Reference.Category == OrderCategory.Conditional &&
                    (Hedged == true ? o.PositionSide == leg : o.ReduceOnly == true) && o.TakeProfit == profit).ToArray();

                if (matching.Length > 1 || active.Any(o => o.Side == side && o.Reference.Category == OrderCategory.Conditional &&
                    (Hedged == true ? o.PositionSide == leg : o.ReduceOnly == true) && o.TakeProfit is null))
                    return _protectionStatus[key] = "Неоднозначная защита. Проверьте Orders.";

                if (prior?.Order is { } known && !active.Any(o => o.Reference == known) && manual is null)
                {
                    _rules.TryRemove(key, out _);
                    return _protectionStatus[key] = "Защита изменилась. Проверьте Orders.";
                }

                var old = matching.SingleOrDefault();

                if (old is not null && prior?.Order != null && old.Reference != prior.Order)
                    return _protectionStatus[key] = "Уровень изменён извне. Проверьте Orders.";

                var reference = prior?.Order ?? old?.Reference;
                decimal basis = position.AveragePrice ?? last;
                var level = manual?.Price ?? prior?.Price ?? old?.Trigger ??
                    basis + (rising ? 1 : -1) * Offset(basis, rule.Distance!.Value, rule.Unit, tick.Value);
                var best = manual.HasValue ? null : prior?.Best;
                bool local = profit && trailing.Enabled;
                bool close = false;

                if (trailing.Enabled && manual is null)
                {
                    var distance = Offset(last, trailing.Distance!.Value, trailing.Unit, tick.Value);

                    if (distance < tick.Value)
                        return _protectionStatus[key] = "Трейлинг меньше шага цены";

                    if (!profit)
                        level = Trail(leg, level, last, distance);
                    else if (best.HasValue || (isLong ? last >= level : last <= level))
                    {
                        best = isLong ? Math.Max(best ?? last, last) : Math.Min(best ?? last, last);
                        var retreat = Offset(best.Value, trailing.Distance.Value, trailing.Unit, tick.Value);
                        close = isLong ? last <= best - retreat : last >= best + retreat;
                    }
                }

                level = _service.PriceToPrecision(key, level);

                if (level <= 0 || (manual.HasValue && level != manual.Value.Price) ||
                    (!best.HasValue && (rising ? level <= last : level >= last)))
                    return _protectionStatus[key] = "Неверная сторона триггера. Проверьте Orders.";

                if (!local && old?.Trigger == level && old.Quantity == position.Quantity)
                {
                    _levels[id] = new Level(level, position.Quantity, old.Reference);
                    continue;
                }

                if (!local && prior?.Price == level && prior.Quantity == position.Quantity && reference != null)
                    continue;

                if (!_rules.TryGetValue(key, out var current) || !ReferenceEquals(current, settings))
                    return _protectionStatus[key] = "Настройки изменились · сверка позиции";

                if (reference != null)
                {
                    writing = true;
                    _protectionStatus[key] = "Замена уровня · временно без защиты";
                    var canceled = await CancelOrderAsync(reference, token).ConfigureAwait(false);

                    if (canceled.State != OrderState.Canceled)
                        throw new InvalidOperationException("Отмена не подтверждена");
                }

                if (local && !close)
                {
                    writing = false;
                    _levels[id] = new Level(level, position.Quantity, null, best);
                    continue;
                }

                var request = new MarketOrderRequest(key, side, position.Quantity, true, Hedged == true ? leg : null,
                    Trigger: close ? null : level, TakeProfit: profit);
                writing = true;
                var result = await CreateMarketOrderAsync(request, token).ConfigureAwait(false);

                if (close && result.State == OrderState.Filled)
                {
                    _levels.Remove(id);
                    return _protectionStatus[key] = "Трейлинг TP исполнен · сверка позиции";
                }


                if (close || Terminal(result.State) || string.IsNullOrWhiteSpace(result.Reference.ExchangeOrderId))
                {
                    _rules.TryRemove(key, out _);
                    return _protectionStatus[key] = "Сверьте исполнение и остаток в Orders";
                }

                _levels[id] = new Level(level, position.Quantity,
                    result.Reference with { Category = OrderCategory.Conditional });
                writing = false;
            }

            return _protectionStatus[key] = string.Join(" · ", _levels.Where(p => p.Key.Key == key)
                .Select(p => $"{p.Key.Leg} {(p.Key.Profit ? "TP" : "SL")} {p.Value.Price}" +
                    (p.Value.Order == null ? $" локально {p.Value.Best}" : "")));
        }
        catch (Exception) when (!writing && !token.IsCancellationRequested)
        {
            return _protectionStatus[key] = "Сопровождение приостановлено до сверки позиции и заявок";
        }
        catch (Exception)
        {
            _rules.TryRemove(key, out _);
            return _protectionStatus[key] = "Защита не подтверждена. Проверьте Orders.";
        }
        finally { _protectionGate.Release(); }
    }
}
