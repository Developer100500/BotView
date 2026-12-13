using QuikSharp.DataStructures;
using QuikSharp.DataStructures.Transaction;

namespace BotView.Services.Integrations.Quik;

public sealed partial class QuikTradingService
{
    /// <summary>Reads the last deal for the exact listing, refusing to use an absent terminal value.</summary>
    public async Task<decimal> FetchLastAsync(InstrumentKey instrument, CancellationToken ct = default)
    {
        ValidateInstrument(instrument);

        if (!await ConnectedAsync(ct).ConfigureAwait(false))
            throw new InvalidOperationException("QUIK не подключён к брокеру.");

        var client = await ClientAsync(ct).ConfigureAwait(false);

        return await NumberAsync(client, instrument, "LAST", ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("QUIK не вернул цену последней сделки.");
    }

    /// <summary>Reads the listing's last trade with a recent exchange time before any local trigger can act.</summary>
    internal async Task<decimal?> FetchFreshLastAsync(InstrumentKey key, CancellationToken ct)
    {
        var last = await FetchLastAsync(key, ct).ConfigureAwait(false);
        var client = await ClientAsync(ct).ConfigureAwait(false);
        var param = await client.Trading.GetParamEx2(key.Board, key.SecurityId, "TIME").WaitAsync(_timeout, ct).ConfigureAwait(false);
        var formatted = param?.ParamImage?.Trim();

        if (!TimeOnly.TryParseExact(formatted, ["HH:mm:ss", "H:mm:ss", "HHmmss"], System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var time))
            return null;

        var now = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, QuikMarketDataProvider.Moscow);
        var age = now.TimeOfDay - time.ToTimeSpan();
        if (age < TimeSpan.FromHours(-23))
            age += TimeSpan.FromDays(1);

        return age >= TimeSpan.Zero && age <= TimeSpan.FromSeconds(10) ? last : null;
    }

    /// <summary>Registers a native conditional request, keeping its identity distinct from the generated order.</summary>
    public async Task<OrderSnapshot> CreateConditionalOrderAsync(ConditionalOrderRequest request, CancellationToken ct = default)
    {
        var client = RequireTrading(ct);
        var key = request.Instrument;
        ValidateOrder(key, request.Side, request.Quantity, false, false, request.PositionSide, false);
        await FetchInstrumentAsync(key, ct).ConfigureAwait(false);

        foreach (var price in new decimal?[] { request.Trigger, request.LimitPrice, request.StopLossTrigger })
        {
            if (price.HasValue && (price.Value <= 0 || price != PriceToPrecision(key, price.Value)))
                throw new ArgumentException("Цена условной заявки должна соответствовать шагу инструмента.");
        }

        bool profit = request.Purpose is ConditionalPurpose.TakeProfit or ConditionalPurpose.Bracket;
        bool bracket = request.Purpose == ConditionalPurpose.Bracket;
        var tick = _instruments[key].PriceStep!.Value;

        if (!Enum.IsDefined(request.Purpose) || bracket != request.StopLossTrigger.HasValue ||
            profit && ((request.TrailOffset ?? tick) < tick || (request.ProtectiveSpread ?? tick) < tick))
            throw new ArgumentException("Неверные параметры условной заявки.");

        var transaction = CreateTransaction(key);
        transaction.ACTION = TransactionAction.NEW_STOP_ORDER;
        transaction.TYPE = TransactionType.L;
        transaction.OPERATION = request.Side == OrderSide.Buy ? TransactionOperation.B : TransactionOperation.S;
        transaction.QUANTITY = (int)request.Quantity;
        transaction.STOPPRICE = request.Trigger;
        transaction.STOPPRICE2 = request.StopLossTrigger;
        transaction.PRICE = request.LimitPrice ?? (key.Market == "futures" && (!profit || bracket)
            ? await client.MarketPriceAsync(key, request.Side, ct).ConfigureAwait(false) : 0m);
        transaction.EXPIRY_DATE = "GTC";
        transaction.STOP_ORDER_KIND = request.Purpose switch
        {
            ConditionalPurpose.Bracket => StopOrderKind.TAKE_PROFIT_AND_STOP_LIMIT_ORDER,
            ConditionalPurpose.TakeProfit => StopOrderKind.TAKE_PROFIT_STOP_ORDER,
            _ => StopOrderKind.SIMPLE_STOP_ORDER
        };
        if (!profit || bracket)
            transaction.MARKET_STOP_LIMIT = request.LimitPrice is null ? YesOrNo.YES : YesOrNo.NO;

        if (profit)
        {
            transaction.MARKET_TAKE_PROFIT = request.LimitPrice is null ? YesOrNo.YES : YesOrNo.NO;
            transaction.OFFSET = request.TrailOffset ?? tick;
            transaction.OFFSET_UNITS = OffsetUnits.PRICE_UNITS;
            transaction.SPREAD = request.ProtectiveSpread ?? tick;
            transaction.SPREAD_UNITS = OffsetUnits.PRICE_UNITS;
        }

        if (request.ActivationOrder is { } activation)
        {
            if (activation.Category != OrderCategory.Regular || activation.Instrument != key ||
                (await FetchOrderAsync(activation, ct).ConfigureAwait(false)).Side == request.Side ||
                request.Purpose == ConditionalPurpose.Entry)
                throw new ArgumentException("Выберите принадлежащую счёту встречную заявку-условие.");

            transaction.BASE_ORDER_KEY = activation.ExchangeOrderId;
            transaction.USE_BASE_ORDER_BALANCE = YesOrNo.YES;
            transaction.ACTIVATE_IF_BASE_ORDER_PARTLY_FILLED = YesOrNo.YES;
            transaction.STOP_ORDER_KIND = request.Purpose switch
            {
                ConditionalPurpose.Bracket => StopOrderKind.ACTIVATED_BY_ORDER_TAKE_PROFIT_AND_STOP_LIMIT_ORDER,
                ConditionalPurpose.TakeProfit => StopOrderKind.ACTIVATED_BY_ORDER_TAKE_PROFIT_STOP_ORDER,
                _ => StopOrderKind.ACTIVATED_BY_ORDER_SIMPLE_STOP_ORDER
            };
        }

        await EnsureAccountAsync(ct, key).ConfigureAwait(false);
        if (_accountReader is null && request.Purpose == ConditionalPurpose.Entry)
        {
            var last = await FetchLastAsync(key, ct).ConfigureAwait(false);
            if (request.Side == OrderSide.Buy ? request.Trigger <= last : request.Trigger >= last)
                throw new ArgumentException("Цена стоп-входа уже достигнута. Проверьте стакан.");
        }

        await ValidateExecutionAsync(key, request.Side, request.Quantity, request.LimitPrice,
            request.Purpose != ConditionalPurpose.Entry && request.ActivationOrder is null, ct).ConfigureAwait(false);
        var reply = await SendOnceAsync(client, key, transaction, ct).ConfigureAwait(false);
        ValidateReply(reply);

        var id = OrderId(reply.OrderNum.GetValueOrDefault())
            ?? await FindOrderNumberAsync(key, reply.TransID, OrderCategory.Conditional, ct).ConfigureAwait(false)
            ?? throw new TradingServiceException(new TradingError("OutcomeUnknown", "QUIK не вернул номер стоп-заявки. Проверьте F6."));

        return new OrderSnapshot(new OrderReference(key, id, OrderCategory.Conditional), OrderId(reply.TransID),
            request.Side, request.LimitPrice.HasValue ? OrderType.StopLimit : OrderType.Stop,
            OrderState.Pending, request.Quantity, null, null, request.LimitPrice, null, null, DateTimeOffset.UtcNow,
            Trigger: request.Trigger, TakeProfit: profit, SecondaryTrigger: request.StopLossTrigger, Purpose: request.Purpose);
    }

    /// <summary>Validates price limits, available lots and the direction of an explicit net close.</summary>
    private async Task ValidateExecutionAsync(InstrumentKey key, OrderSide side, decimal quantity, decimal? price,
        bool closeNet, CancellationToken ct)
    {
        if (key.Market == "bonds" && _instruments.TryGetValue(key, out var terms) &&
            (terms.Currency is not (null or "RUB") || terms.SettlementCurrency is not (null or "RUB")))
            throw new NotSupportedException("Для этого режима BotView поддерживает облигации с рублёвым номиналом и расчётами.");

        if (_accountReader is null && price is { } limit)
        {
            var client = await ClientAsync(ct).ConfigureAwait(false);
            var min = await NumberAsync(client, key, "PRICEMIN", ct).ConfigureAwait(false);
            var max = await NumberAsync(client, key, "PRICEMAX", ct).ConfigureAwait(false);

            if ((min is > 0 && limit < min) || (max is > 0 && limit > max))
                throw new ArgumentException("Цена за пределами торгового коридора QUIK.");
        }

        if (closeNet || side == OrderSide.Sell && key.Market != "futures")
        {
            var positions = await FetchPositionsAsync(key, ct).ConfigureAwait(false);
            var opposite = side == OrderSide.Sell ? PositionSide.Long : PositionSide.Short;
            var holding = positions.SingleOrDefault(p => p.Instrument == key && p.Side == opposite);
            var available = Math.Max(0, holding?.AvailableQuantity ?? holding?.Quantity ?? 0);

            if (_accountReader is null && (key.Market == "bonds" || closeNet))
            {
                var other = (await FetchOpenOrdersAsync(key, ct).ConfigureAwait(false)).Where(o => o.Side == side);
                if (closeNet && other.Any())
                    throw new InvalidOperationException("Есть встречная заявка. Закрытие требует сверки в F6.");

                available = Math.Max(0, available - other.Where(o => o.Reference.Category == OrderCategory.Conditional)
                    .Sum(o => o.RemainingQuantity ?? o.Quantity));
            }

            if (quantity > available && (closeNet || key.Market == "bonds" ||
                !await CanShortSharesAsync(key, quantity, price, ct).ConfigureAwait(false)))
                throw new InvalidOperationException("QUIK: объём превышает подтверждённый доступный остаток.");
        }

        if (_accountReader is null && side == OrderSide.Buy && !closeNet && key.Market != "futures")
        {
            var client = await ClientAsync(ct).ConfigureAwait(false);
            var proposed = price ?? 0m;
            var capacity = await QuikBridge.CapacityAsync(client, key, RequireProfile().Quik!, proposed,
                side, !price.HasValue, _timeout, ct).ConfigureAwait(false);

            if (capacity >= 0 && capacity < quantity)
                throw new InvalidOperationException("Объём превышает доступную покупку по расчёту QUIK.");
        }

        RequireTrading(ct);
    }

    /// <summary>Checks broker-computed sell capacity for the proposed share order.</summary>
    private async Task<bool> CanShortSharesAsync(InstrumentKey key, decimal quantity, decimal? price, CancellationToken ct)
    {
        if (_accountReader is not null)
            return false;

        var client = await ClientAsync(ct).ConfigureAwait(false);
        var route = RequireProfile().Quik!;
        var at = price ?? 0m;

        return await QuikBridge.CapacityAsync(client, key, route, at, OrderSide.Sell, !price.HasValue, _timeout, ct).ConfigureAwait(false) >= quantity;
    }
}
