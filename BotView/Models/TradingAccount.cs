using System.Diagnostics;
using System.Text.Json.Serialization;

namespace BotView.Models;

public enum TradingEnvironment { Testnet, Production }

public enum TradingMarket { CryptoSpot, UsdtFutures, MoexShares, MoexFutures, MoexBonds }

/// <summary>Terminal routing metadata; it contains no API credentials.</summary>
public sealed record QuikAccountOptions(string Host, int Port, string FirmId, string ClientCode,
    string TradeAccount, int LimitKind);

public sealed record TradingAccountProfile(Guid Id, string Name, string Exchange,
    TradingEnvironment Environment, TradingMarket Market = TradingMarket.CryptoSpot, QuikAccountOptions? Quik = null)
{
    public string DisplayName => Quik is { } route
        ? $"{Name} · {Market} · {route.Host}:{route.Port} · {route.TradeAccount}"
        : $"{Name} · {Exchange} · {Market} · {(Environment == TradingEnvironment.Testnet ? "Testnet" : "Mainnet")}";
}

public sealed record TradingAccountsSettings(
    IReadOnlyList<TradingAccountProfile> Profiles, IReadOnlyDictionary<string, Guid> ActiveProfiles);

/// <summary>
/// Disposable in-memory key material. 
/// Never serialize this object or use records with generated ToString.
/// </summary>
[DebuggerDisplay("Account credentials (redacted)")]
public sealed class AccountCredentials : IDisposable
{
    private readonly char[] _apiKey;
    private readonly char[] _secret;
    private bool _disposed;

    public AccountCredentials(string apiKey, string secret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);
        _apiKey = apiKey.ToCharArray();
        _secret = secret.ToCharArray();
    }

    [JsonIgnore]
    public string ApiKey
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            return new(_apiKey);
        }
    }

    [JsonIgnore]
    public string Secret
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            return new(_secret);
        }
    }

    public AccountCredentials Copy() => new(ApiKey, Secret);

    public override string ToString() => "Account credentials (redacted)";

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Array.Clear(_apiKey);
        Array.Clear(_secret);
    }
}

public sealed record AccountPermissions(bool? CanTrade = null, bool? CanWithdraw = null);

public sealed record AccountVerificationResult(bool Connected, AccountPermissions Permissions, string Message);
