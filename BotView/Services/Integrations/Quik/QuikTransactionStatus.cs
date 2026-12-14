using System.Text.RegularExpressions;
using QuikSharp.DataStructures.Transaction;

namespace BotView.Services.Integrations.Quik;

/// <summary>Applies the same native transaction status semantics during dispatch and journal reconciliation.</summary>
internal static class QuikTransactionStatus
{
    /// <summary>Reports whether the status confirms registration or an accepted cancellation.</summary>
    internal static bool Accepted(int status) => status == 3;

    /// <summary>Reports whether the status may be followed by a final broker reply.</summary>
    internal static bool InProgress(int status) => status is 0 or 1 or 15;

    /// <summary>Identifies definitive rejection, including gate, exchange and pre-trade limit failures.</summary>
    internal static bool Rejected(int status) => status is 2 or 4 or 5 or 6 or 10 or 11 or 13 or 14 or 16;

    /// <summary>Reports the terminal-side diagnostic for a transaction that QUIKSharp could not send.</summary>
    internal static TradingError DispatchError(Transaction transaction)
    {
        var details = Regex.Replace(transaction.ErrorMessage ?? "", @"[\p{Cc}\p{Cf}\s]+", " ").Trim();
        foreach (var value in new[] { transaction.FIRM_ID, transaction.ACCOUNT, transaction.CLIENT_CODE }
            .OfType<string>().Where(value => !string.IsNullOrWhiteSpace(value)).OrderByDescending(value => value.Length))
        {
            details = Regex.Replace(details, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(value)}(?![\p{{L}}\p{{N}}])",
                "[скрыто]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        if (details.Length > 280)
            details = details[..280].TrimEnd() + "…";

        var id = transaction.TRANS_ID is > 0 ? $" (TRANS_ID {transaction.TRANS_ID})" : "";
        var reason = details.Length == 0 ? " Текст ошибки от терминала не получен." : $" {details}";

        return new TradingError("TransactionRejected", $"QUIK отклонил транзакцию при отправке{id}.{reason}");
    }

    /// <summary>Describes a failed reply using native numeric codes without storing raw broker messages.</summary>
    internal static TradingError Error(TransactionReply reply)
    {
        var reason = reply.Status switch
        {
            2 => "Транзакция не дошла до торговой системы",
            4 => "Торговая система отклонила транзакцию",
            5 => "QUIK отклонил транзакцию при проверке параметров или прав",
            6 => "Транзакция не прошла проверку лимитов счёта",
            10 => "Торговая система не поддерживает эту операцию",
            11 => "QUIK отклонил электронную подпись",
            13 => "QUIK предотвратил сделку с тем же счётом",
            14 => "Транзакция не прошла дополнительные ограничения",
            16 => "Транзакция отменена при проверке ограничений",
            _ => "Результат транзакции неизвестен. Сверьте заявки в F6"
        };

        var code = reply.ErrorCode != 0 ? $", код {reply.ErrorCode}" : "";
        return new TradingError(Rejected(reply.Status) ? "TransactionRejected" : "OutcomeUnknown",
            $"{reason} (QUIK {reply.Status}{code}, TRANS_ID {reply.TransID}).");
    }
}
