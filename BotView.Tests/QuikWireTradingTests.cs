using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using BotView.Configuration;
using BotView.Services.Integrations.Quik;
using QuikSharp.DataStructures;
using QuikSharp.DataStructures.Transaction;

namespace BotView.Tests;

/// <summary>Exercises the actual QUIKSharp transaction serializer and callback reader on loopback.</summary>
[Collection("QUIK live reads")]
public sealed class QuikWireTradingTests
{
    /// <summary>Verifies one wire request for each action and waits for the final native callback.</summary>
    [Theory]
    [InlineData("TQBR", "SBER")]
    [InlineData("TQCB", "BOND")]
    public async Task NativeClientSendsAndCorrelatesAllTradeActions(string board, string symbol)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var bridge = LoopbackBridge.Start();
        var run = bridge.RunAsync(ct);
        await using var client = new QuikTransactionClient(new QuikConnectionOptions { Port = bridge.Port });

        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
            foreach (var action in new[] { TransactionAction.NEW_ORDER, TransactionAction.NEW_STOP_ORDER,
                         TransactionAction.KILL_ORDER, TransactionAction.KILL_STOP_ORDER })
            {
                var request = new Transaction
                {
                    ACTION = action,
                    CLASSCODE = board,
                    SECCODE = symbol,
                    ACCOUNT = "demo-account",
                    CLIENT_CODE = "demo-client",
                    PRICE = 97.50m,
                    QUANTITY = 2,
                    TYPE = TransactionType.L,
                    OPERATION = TransactionOperation.B
                };

                if (action == TransactionAction.NEW_STOP_ORDER)
                    request.STOPPRICE = 98.25m;
                if (action == TransactionAction.KILL_ORDER)
                    request.ORDER_KEY = "9000000001";
                if (action == TransactionAction.KILL_STOP_ORDER)
                    request.STOP_ORDER_KEY = "9000000002";

                var reply = await client.SendAsync(request, ct);
                Assert.Equal(request.TRANS_ID, reply.TransID);
                Assert.Equal(3, reply.Status);
                Assert.Equal(9000000003L, reply.OrderNum);
            }

            var frames = bridge.Requests.ToArray();
            Assert.Equal(4, frames.Length);
            Assert.All(frames, frame =>
            {
                Assert.Equal(board, frame["CLASSCODE"]?.ToString());
                Assert.Equal(symbol, frame["SECCODE"]?.ToString());
                Assert.Equal("demo-account", frame["ACCOUNT"]?.ToString());
                Assert.Equal("demo-client", frame["CLIENT_CODE"]?.ToString());
                Assert.False(frame.ContainsKey("FIRM_ID"));
            });

            Assert.Equal("NEW_ORDER", frames[0]["ACTION"]?.ToString());
            Assert.Equal(97.50m, decimal.Parse(frames[0]["PRICE"]!.ToString(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture));
            Assert.Equal("NEW_STOP_ORDER", frames[1]["ACTION"]?.ToString());
            Assert.Equal(98.25m, decimal.Parse(frames[1]["STOPPRICE"]!.ToString(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture));
            Assert.Equal("ru-RU", CultureInfo.CurrentCulture.Name);
            Assert.Equal("KILL_ORDER", frames[2]["ACTION"]?.ToString());
            Assert.Equal("9000000001", frames[2]["ORDER_KEY"]?.ToString());
            Assert.Equal("KILL_STOP_ORDER", frames[3]["ACTION"]?.ToString());
            Assert.Equal("9000000002", frames[3]["STOP_ORDER_KEY"]?.ToString());
            Assert.Equal(4, frames.Select(frame => frame["TRANS_ID"]?.ToString()).Distinct().Count());
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            await timeout.CancelAsync();
            await run;
        }
    }

    /// <summary>Surfaces the Lua diagnostic through the actual QUIKSharp negative-ID response.</summary>
    [Fact]
    public async Task NativeClientReportsTerminalRejectionWithoutSendingAgain()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        using var bridge = LoopbackBridge.Start();
        bridge.Rejection = "Неизвестный торговый счёт demo-account.\r\nПроверьте код demo-client.";
        var run = bridge.RunAsync(ct);
        await using var client = new QuikTransactionClient(new QuikConnectionOptions { Port = bridge.Port });

        try
        {
            var request = new Transaction
            {
                ACTION = TransactionAction.NEW_ORDER,
                CLASSCODE = "TQBR",
                SECCODE = "DEMO",
                ACCOUNT = "demo-account",
                CLIENT_CODE = "demo-client",
                PRICE = 100,
                QUANTITY = 1,
                TYPE = TransactionType.L,
                OPERATION = TransactionOperation.B
            };

            var error = await Assert.ThrowsAsync<TradingServiceException>(() => client.SendAsync(request, ct));

            Assert.Equal("TransactionRejected", error.Error.Code);
            Assert.Contains($"TRANS_ID {request.TRANS_ID}", error.Message);
            Assert.Contains("Неизвестный торговый счёт [скрыто]. Проверьте код [скрыто].", error.Message);
            Assert.DoesNotContain("demo-account", error.Message);
            Assert.DoesNotContain("demo-client", error.Message);
            Assert.Single(bridge.Requests);
        }
        finally
        {
            await timeout.CancelAsync();
            await run;
        }
    }

    private sealed class LoopbackBridge(TcpListener requests, TcpListener callbacks) : IDisposable
    {
        internal int Port => ((IPEndPoint)requests.LocalEndpoint).Port;
        internal System.Collections.Concurrent.ConcurrentQueue<JsonObject> Requests { get; } = new();
        internal string? Rejection { get; set; }

        /// <summary>Reserves adjacent loopback ports for the stock Lua request and callback protocol.</summary>
        internal static LoopbackBridge Start()
        {
            for (int attempt = 0; attempt < 20; attempt++)
            {
                var requests = new TcpListener(IPAddress.Loopback, 0);
                requests.Start();
                int port = ((IPEndPoint)requests.LocalEndpoint).Port;
                if (port == 65535)
                {
                    requests.Stop();
                    continue;
                }

                var callbacks = new TcpListener(IPAddress.Loopback, port + 1);
                try
                {
                    callbacks.Start();
                    return new LoopbackBridge(requests, callbacks);
                }
                catch (SocketException)
                {
                    requests.Stop();
                    callbacks.Stop();
                }
            }

            throw new InvalidOperationException("No adjacent test ports were available.");
        }

        /// <summary>Receives test frames and returns broker acknowledgements through the separate callback socket.</summary>
        internal async Task RunAsync(CancellationToken ct)
        {
            try
            {
                using var responses = await requests.AcceptTcpClientAsync(ct);
                using var events = await callbacks.AcceptTcpClientAsync(ct);
                using var reader = new StreamReader(responses.GetStream(), Encoding.UTF8);
                using var output = new StreamWriter(responses.GetStream(), new UTF8Encoding(false)) { AutoFlush = true };
                using var notify = new StreamWriter(events.GetStream(), new UTF8Encoding(false)) { AutoFlush = true };

                while (await reader.ReadLineAsync(ct) is { } line)
                {
                    var request = JsonNode.Parse(line)!.AsObject();
                    var command = request["cmd"]!.ToString();

                    if (command == "sendTransaction")
                    {
                        var transaction = request["data"]!.AsObject();
                        Requests.Enqueue((JsonObject)transaction.DeepClone());
                        if (Rejection is { } reason)
                        {
                            request["cmd"] = "lua_transaction_error";
                            request["lua_error"] = reason;
                        }
                        else
                        {
                            var id = int.Parse(transaction["TRANS_ID"]!.ToString(), CultureInfo.InvariantCulture);
                            await ReplyAsync(notify, id, 15, 9000000000L, ct);
                            await ReplyAsync(notify, id, 3, 9000000003L, ct);
                            request["data"] = true;
                        }
                    }
                    else
                    {
                        request["data"] = command switch
                        {
                            "getInfoParam" => JsonValue.Create("12:00:00"),
                            "getWorkingFolder" or "getScriptPath" => JsonValue.Create(Path.GetTempPath()),
                            "isConnected" or "is_quik" => JsonValue.Create(1),
                            "ping" => JsonValue.Create("Pong"),
                            _ => throw new InvalidDataException($"Unexpected QUIKSharp request {command}.")
                        };
                    }

                    await output.WriteLineAsync(request.ToJsonString().AsMemory(), ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }

        /// <summary>Writes a native reply frame for transaction id, status and exchange order number.</summary>
        private static Task ReplyAsync(StreamWriter stream, int id, int status, long order, CancellationToken ct)
        {
            var response = new JsonObject
            {
                ["cmd"] = "OnTransReply",
                ["t"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["data"] = new JsonObject { ["trans_id"] = id, ["status"] = status, ["order_num"] = order }
            };
            return stream.WriteLineAsync(response.ToJsonString().AsMemory(), ct);
        }

        /// <summary>Releases both temporary test sockets.</summary>
        public void Dispose()
        {
            requests.Stop();
            callbacks.Stop();
        }
    }
}
