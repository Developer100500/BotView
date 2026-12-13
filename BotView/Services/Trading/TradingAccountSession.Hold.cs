namespace BotView.Services.Trading;

public sealed partial class TradingAccountSession
{
    private sealed class HoldState
    {
        public TaskCompletionSource Release { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Flatten;
        public bool Closing;
    }

    private readonly Dictionary<InstrumentKey, HoldState> _holds = [];

    /// <summary>Signals release for key even when the exchange has yet to acknowledge the entry.</summary>
    internal void Release(InstrumentKey key)
    {
        lock (_sync)
            _holds.GetValueOrDefault(key)?.Release.TrySetResult();
    }

    /// <summary>Transfers exit ownership for key to Esc and waits for pending entry reconciliation via token.</summary>
    private async Task<bool> TakeOverHoldAsync(InstrumentKey key, CancellationToken token)
    {
        HoldState? state;

        lock (_sync)
        {
            if (!_holds.TryGetValue(key, out state))
                return true;

            state.Flatten = true;
            state.Release.TrySetResult();
        }

        await state.Finished.Task.WaitAsync(token).ConfigureAwait(false);

        return !state.Closing;
    }

    /// <summary>Returns whether a held entry for key still owns its exit.</summary>
    internal bool Holding(InstrumentKey key)
    {
        lock (_sync)
            return _holds.ContainsKey(key);
    }

    /// <summary>Reserves one isolated market entry request and tracks its lifetime independently of the view.</summary>
    internal async Task<string> HoldAsync(MarketOrderRequest request)
    {
        var key = request.Instrument;
        bool quik = MoexMarkets.IsMoex(Account.Market);
        if (request.Side == OrderSide.Sell && !Capabilities(key).HasFlag(TradingCapabilities.ShortSelling))
            return "Короткое удержание недоступно.";
        var state = new HoldState();
        var release = state.Release;

        lock (_sync)
        {
            if (!CanExecuteTrades || !Capabilities(key).HasFlag(TradingCapabilities.HoldPosition) || !Hedged.HasValue ||
                !_orderInputs.ContainsKey(key) || !_holds.TryAdd(key, state))
                return "Удержание недоступно";
        }

        try
        {
            var token = _stop.Token;
            var leg = request.Side == OrderSide.Buy ? PositionSide.Long : PositionSide.Short;
            var before = await _service.FetchPositionsAsync(key, token).ConfigureAwait(false);

            if (before.Any(p => p.Instrument == key && p.Quantity != 0) ||
                (await _service.FetchOpenOrdersAsync(key, token).ConfigureAwait(false)).Any(o => o.Reference.Instrument == key))
                return "Для удержания нужны пустая позиция и отсутствие заявок.";

            if (release.Task.IsCompleted)
                return "Вход отменён до отправки";

            var entry = await CreateMarketOrderAsync(request, token).ConfigureAwait(false);
            await release.Task.WaitAsync(token).ConfigureAwait(false);

            if (!Terminal(entry.State))
            {
                try { await CancelOrderAsync(entry.Reference, token).ConfigureAwait(false); }
                catch (Exception) when (!token.IsCancellationRequested) { }
            }

            if (string.IsNullOrWhiteSpace(entry.Reference.ExchangeOrderId))
                return "Нет идентификатора входа. Проверьте Orders.";

            for (int attempt = 0; (!quik || attempt < 20) && (!Terminal(entry.State) || !entry.FilledQuantity.HasValue); attempt++)
            {
                await Task.Delay(300, token).ConfigureAwait(false);

                try { entry = await _service.FetchOrderAsync(entry.Reference, token).ConfigureAwait(false); }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    lock (_sync) _message = "Закрытие не подтверждено";
                }
            }

            if (!Terminal(entry.State) || !entry.FilledQuantity.HasValue)
                return "Не удалось сверить удержание. Проверьте F6.";

            if (entry.FilledQuantity <= 0)
                return "Вход не исполнен";

            lock (_sync)
            {
                if (state.Flatten)
                    return "Удержание завершает Esc";

                state.Closing = true;
            }

            var positions = await ReadHeldPositionsAsync(key, token).ConfigureAwait(false);
            var position = positions.SingleOrDefault(p => p.Instrument == key && p.Side == leg && p.Quantity > 0);

            if (position is null)
                return "Открытый остаток не найден. Проверьте Orders.";

            var amount = Math.Min(entry.FilledQuantity.Value, position.Quantity);
            var exit = new MarketOrderRequest(key, leg == PositionSide.Long ? OrderSide.Sell : OrderSide.Buy,
                amount, !quik, Hedged == true ? leg : null, CloseNetPosition: quik);
            var result = await CreateMarketOrderAsync(exit, token).ConfigureAwait(false);

            if (!Terminal(result.State) && !string.IsNullOrWhiteSpace(result.Reference.ExchangeOrderId))
            {
                for (int attempt = 0; attempt < 5 && !Terminal(result.State); attempt++)
                {
                    await Task.Delay(500, token).ConfigureAwait(false);
                    result = await _service.FetchOrderAsync(result.Reference, token).ConfigureAwait(false);
                }
            }

            return result.State == OrderState.Filled && result.FilledQuantity == amount
                ? $"Закрыто {amount}" : "Закрытие не подтверждено. Проверьте Orders.";
        }
        catch (Exception)
        {
            return "Закрытие не подтверждено. Проверьте Orders.";
        }
        finally
        {
            lock (_sync) _holds.Remove(key);
            state.Finished.TrySetResult();
        }
    }

    /// <summary>Retries position reads for key until reconnection or session cancellation via token.</summary>
    private async Task<IReadOnlyList<PositionSnapshot>> ReadHeldPositionsAsync(InstrumentKey key, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();

            try { return await _service.FetchPositionsAsync(key, token).ConfigureAwait(false); }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                lock (_sync) _message = "Закрытие не подтверждено";
                await Task.Delay(1000, token).ConfigureAwait(false);
            }
        }
    }
}
