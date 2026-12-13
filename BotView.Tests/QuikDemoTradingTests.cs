using BotView.Configuration;
using BotView.Services.Integrations.Quik;
using System.Globalization;

namespace BotView.Tests;

/// <summary>Explicitly enabled smoke checks for a user-selected training terminal and test order.</summary>
[Collection("QUIK live reads")]
public sealed class QuikDemoTradingTests
{
    /// <summary>Posts and cancels one lot or contract using the requested demo route, code and limit price.</summary>
    [Fact]
    [Trait("Category", "QuikDemoTrading")]
    public async Task DemoLimitCanBeRegisteredAndCanceled()
    {
        var config = Environment.GetEnvironmentVariable("BOTVIEW_QUIK_DEMO_ORDER")?.Split('|');
        if (Environment.GetEnvironmentVariable("BOTVIEW_QUIK_DEMO_CONFIRM") != "TRAINING_TERMINAL_ONLY" ||
            config is not [var board, var sec, var firm, var account, var client, var limit, var price])
        {
            Assert.Skip("Enable an explicitly selected training terminal and test order as described in docs/quik.md.");
            return;
        }

        Assert.True(MoexMarkets.Boards.TryGetValue(board, out var market));
        Assert.True(int.TryParse(limit, CultureInfo.InvariantCulture, out var kind) && kind >= 0);
        Assert.True(decimal.TryParse(price, NumberStyles.Number, CultureInfo.InvariantCulture, out var limitPrice) && limitPrice > 0);
        var ct = TestContext.Current.CancellationToken;
        var options = QuikConnectionOptions.Load();
        var profile = new TradingAccountProfile(Guid.NewGuid(), "QUIK training check", "quik", TradingEnvironment.Testnet,
            market, new QuikAccountOptions(options.Host, options.Port, firm, client, account, kind));
        await using var service = new QuikTradingService(profile, allowAuthorization: true);
        var key = MoexMarkets.Key(board, sec);

        await service.AuthorizeAsync(true, ct, key);
        var entry = await service.CreateLimitOrderAsync(new LimitOrderRequest(key, OrderSide.Buy, 1, limitPrice), ct);
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        OrderSnapshot? visible = null;

        for (int attempt = 0; attempt < 12 && visible is null; attempt++)
        {
            var open = await service.FetchOpenOrdersAsync(key, cleanup.Token);
            visible = open.FirstOrDefault(o => o.Reference == entry.Reference);
            if (visible is null)
                await Task.Delay(TimeSpan.FromMilliseconds(250), cleanup.Token);
        }

        Assert.NotNull(visible);
        var order = await service.CancelOrderAsync(entry.Reference, cleanup.Token);

        for (int attempt = 0; attempt < 12 && !TradingAccountSession.Terminal(order.State); attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(300), cleanup.Token);
            order = await service.FetchOrderAsync(entry.Reference, cleanup.Token);
        }

        Assert.Equal(OrderState.Canceled, order.State);
        Assert.Equal(0m, order.FilledQuantity);
    }
}
