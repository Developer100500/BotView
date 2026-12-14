using System.Globalization;
using System.IO;
using System.Text.Json;
using QuikSharp.DataStructures;
using QuikSharp.DataStructures.Transaction;

namespace BotView.Services.Integrations.Quik;

/// <summary>Persists only transaction routing and reconciliation identifiers across BotView restarts.</summary>
internal sealed class QuikTransactionJournal(string path)
{
    internal static QuikTransactionJournal Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BotView", "quik-transactions.json"));

    internal sealed record Entry(Guid Id, string Connection, string Account, InstrumentKey Key, TransactionAction Action,
        DateTimeOffset SentAt, string? Target, string? TransactionId, string? OrderId, string State,
        string? DispatchError = null);

    private readonly object _sync = new();

    /// <summary>Records the intended dispatch, rejecting duplicates while the previous outcome remains ambiguous.</summary>
    internal Guid Begin(TradingAccountContext account, InstrumentKey key, Transaction transaction)
    {
        lock (_sync)
        {
            var entries = Load();
            var target = transaction.ORDER_KEY ?? transaction.STOP_ORDER_KEY;
            if (entries.Any(e => e.Connection == account.ConnectionId && e.Account == account.AccountId && e.Key == key &&
                e.State == "Неизвестно" && (e.Target is null && target is null || target is not null &&
                    e.Target == target && e.Action == transaction.ACTION)))
                throw new TradingServiceException(new TradingError("OutcomeUnknown",
                    "У предыдущей транзакции QUIK неизвестен результат. Сверьте заявки в F6."));

            var id = Guid.NewGuid();
            entries.Add(new Entry(id, account.ConnectionId, account.AccountId, key, transaction.ACTION!.Value,
                DateTimeOffset.UtcNow, target, null, null, "Неизвестно"));
            Save(entries);

            return id;
        }
    }

    /// <summary>Records acknowledgement and IDs after a dispatch or preserves the unknown outcome after loss of reply.</summary>
    internal void Update(Guid id, long? transactionId, TransactionReply? reply, string? dispatchError = null)
    {
        lock (_sync)
        {
            var entries = Load();
            var index = entries.FindIndex(e => e.Id == id);
            if (index < 0)
                return;

            var entry = entries[index];
            var nativeId = reply?.TransID ?? transactionId;
            var order = reply?.OrderNum;
            var state = dispatchError is not null ? "Отклонена" : reply?.Status switch
            {
                int status when QuikTransactionStatus.Accepted(status) && (order is > 0 || entry.Target is not null) => "Подтверждена",
                int status when QuikTransactionStatus.Rejected(status) => "Отклонена",
                _ => "Неизвестно"
            };
            entries[index] = entry with
            {
                TransactionId = nativeId is > 0 ? nativeId?.ToString(CultureInfo.InvariantCulture) : null,
                OrderId = order is > 0 ? order?.ToString(CultureInfo.InvariantCulture) : null,
                State = state,
                DispatchError = dispatchError
            };
            Save(entries);
        }
    }

    /// <summary>Correlates persisted entries with account-owned native rows by category and transaction or target ID.</summary>
    internal void Reconcile(TradingAccountContext account, InstrumentKey key, IReadOnlyList<OrderSnapshot> orders)
    {
        lock (_sync)
        {
            var entries = Load();
            bool changed = false;
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (e.Connection != account.ConnectionId || e.Account != account.AccountId || e.Key != key ||
                    e.State is not ("Неизвестно" or "Подтверждена"))
                    continue;

                var category = e.Action is TransactionAction.NEW_STOP_ORDER or TransactionAction.KILL_STOP_ORDER
                    ? OrderCategory.Conditional : OrderCategory.Regular;
                var match = orders.FirstOrDefault(o => o.Reference.Category == category &&
                    (e.Target is { } target
                        ? o.Reference.ExchangeOrderId == target && TradingAccountSession.Terminal(o.State)
                        : e.OrderId == o.Reference.ExchangeOrderId ||
                          e.TransactionId is not null && e.TransactionId == o.ClientOrderId &&
                          (o.CreatedAt is null || o.CreatedAt >= e.SentAt.AddMinutes(-1))));

                if (match is null)
                    continue;

                entries[i] = e with { OrderId = match.Reference.ExchangeOrderId, State = $"Сверена · {match.State}" };
                changed = true;
            }

            if (changed)
                Save(entries);
        }
    }

    /// <summary>Returns the current unresolved transactions for this exact account and listing.</summary>
    internal Entry[] Unresolved(TradingAccountContext account, InstrumentKey key)
    {
        lock (_sync)
            return Load().Where(e => e.Connection == account.ConnectionId && e.Account == account.AccountId &&
                e.Key == key && e.State == "Неизвестно").ToArray();
    }

    /// <summary>Records the user's verification for the exact unresolved records included in the F6 confirmation.</summary>
    internal void ResolveManually(TradingAccountContext account, InstrumentKey key, IReadOnlySet<Guid> verified)
    {
        lock (_sync)
        {
            var entries = Load();
            bool changed = false;
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (e.Connection != account.ConnectionId || e.Account != account.AccountId || e.Key != key ||
                    e.State != "Неизвестно" || !verified.Contains(e.Id))
                    continue;

                entries[i] = e with { State = "Сверена пользователем" };
                changed = true;
            }

            if (changed)
                Save(entries);
        }
    }

    /// <summary>Reads the local journal under its lock, treating an absent file as an empty journal.</summary>
    private List<Entry> Load() => File.Exists(path)
        ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path)) ?? [] : [];

    /// <summary>Atomically publishes history, retaining every unresolved entry and up to 2,000 recent resolved entries.</summary>
    private void Save(List<Entry> entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var retained = entries.Where(e => e.State == "Неизвестно")
            .Concat(entries.Where(e => e.State != "Неизвестно").TakeLast(2000)).ToArray();
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, retained);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
    }
}
