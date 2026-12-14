using BotView.Configuration;
using BotView.Models;
using BotView.Services.Integrations.Quik;

namespace BotView.Services.Trading;

/// <summary>Application-owned sessions survive window closure. Only explicit account changes retire them.</summary>
public sealed class TradingSessionManager : IAsyncDisposable
{
    private readonly ITradingAccountStore _profiles;
    private readonly ICredentialStore _credentials;
    private readonly Func<TradingAccountProfile, AccountCredentials?, ITradingService> _factory;
    private readonly Func<QuikConnectionOptions, string, CancellationToken, Task<IReadOnlyList<QuikAccountDetails>>> _discoverQuik;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private readonly Dictionary<Guid, TradingAccountSession> _sessions = new();
    private readonly HashSet<Guid> _invalidated = new();
    private readonly Dictionary<Guid, TradingAccountProfile> _sessionProfiles = new();
    private readonly Dictionary<Guid, TradingAccountProfile> _terminalProfiles = new();
    private readonly CancellationTokenSource _stop = new();
    private int _revision;
    private bool _disposed;

    public int Revision => Volatile.Read(ref _revision);

    public bool HasLocalQuikProtection
    {
        get
        {
            lock (_sync)
                return _sessions.Values.Any(session => session.HasLocalQuikProtection);
        }
    }

    /// <summary>Builds the application manager without reading credentials or connecting until requested.</summary>
    public TradingSessionManager(ITradingAccountStore profiles, ICredentialStore credentials)
        : this(profiles, credentials, CreateService) { }

    /// <summary>Selects the market service. Credentials are unused for QUIK.</summary>
    private static ITradingService CreateService(TradingAccountProfile profile, AccountCredentials? credentials) =>
        profile.Market switch
        {
            TradingMarket.CryptoSpot or TradingMarket.UsdtFutures => TradingServiceFactory.CreateCryptoService(profile, credentials),
            TradingMarket.MoexShares or TradingMarket.MoexFutures or TradingMarket.MoexBonds => TradingServiceFactory.CreateMoexService(profile),
            _ => throw new NotSupportedException("Unsupported trading market.")
        };

    /// <summary>Injects a deterministic exchange adapter factory for tests.</summary>
    internal TradingSessionManager(ITradingAccountStore profiles, ICredentialStore credentials,
        Func<TradingAccountProfile, AccountCredentials?, ITradingService> factory,
        Func<QuikConnectionOptions, string, CancellationToken, Task<IReadOnlyList<QuikAccountDetails>>>? discoverQuik = null)
    {
        _profiles = profiles;
        _credentials = credentials;
        _factory = factory;
        _discoverQuik = discoverQuik ?? DiscoverTerminalAccountsAsync;

        if (profiles is ITradingProfileNotifications changes)
            changes.Changed += ProfilesChanged;
        if (credentials is ICredentialNotifications keys)
            keys.CredentialsChanged += CredentialsChanged;
    }

    /// <summary>Returns profile metadata only; missing keys remain an explicit UI state.</summary>
    public TradingAccountsSettings Settings() => _profiles.Load();

    /// <summary>Includes terminal-derived accounts for the standalone account overview without persisting them.</summary>
    internal TradingAccountsSettings OverviewSettings()
    {
        var saved = Settings();
        lock (_sync)
            return saved with { Profiles = saved.Profiles.Concat(_terminalProfiles.Values).ToArray() };
    }

    /// <summary>Finds either a saved account or a route obtained from the current terminal.</summary>
    internal TradingAccountProfile? FindProfile(Guid id)
    {
        lock (_sync)
        {
            if (_terminalProfiles.TryGetValue(id, out var terminal))
                return terminal;
        }

        return _profiles.Load().Profiles.SingleOrDefault(p => p.Id == id);
    }

    /// <summary>Uses the live terminal only when it supplies an unambiguous route for the book's class.</summary>
    internal async Task<TradingAccountProfile> ResolveQuikProfileAsync(QuikConnectionOptions options,
        TradingMarket market, InstrumentKey instrument, CancellationToken ct)
    {
        if (!MoexMarkets.Matches(instrument, market))
            throw new ArgumentException("Класс инструмента не соответствует рынку стакана.", nameof(instrument));

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        var details = await _discoverQuik(options, instrument.Board, linked.Token).ConfigureAwait(false);
        linked.Token.ThrowIfCancellationRequested();

        var candidates = details.Where(detail => MoexMarkets.HasBoard(detail.Classes, instrument.Board) &&
                detail.LimitKind >= 0 && !string.IsNullOrWhiteSpace(detail.Firm) && !string.IsNullOrWhiteSpace(detail.Account) &&
                (market == TradingMarket.MoexFutures || !string.IsNullOrWhiteSpace(detail.Client)))
            .GroupBy(detail => (detail.Firm, detail.Account, detail.Client)).ToArray();

        if (candidates.Length != 1)
        {
            var message = candidates.Length == 0
                ? $"QUIK не вернул реквизиты счёта для класса {instrument.Board}."
                : $"QUIK вернул несколько счетов для класса {instrument.Board}. Торговый счёт не определён.";
            throw new TradingServiceException(new TradingError("QuikAccountRoute", message));
        }

        // Settlement records of the same account do not represent different destinations for an order.
        var selected = candidates[0].OrderByDescending(detail => market == TradingMarket.MoexFutures && detail.LimitKind == 2)
            .ThenByDescending(detail => detail.LimitKind).First();
        var route = new QuikAccountOptions(options.Host, options.Port, selected.Firm, selected.Client, selected.Account, selected.LimitKind);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var existing = _terminalProfiles.Values.FirstOrDefault(profile => profile.Market == market && profile.Quik == route);
            if (existing is not null)
                return existing;

            var profile = new TradingAccountProfile(Guid.NewGuid(), $"QUIK · {selected.Account}", "quik",
                TradingEnvironment.Production, market, route);
            _terminalProfiles.Add(profile.Id, profile);

            return profile;
        }
    }

    /// <summary>Reads routing metadata from the same endpoint used by the order book.</summary>
    private static async Task<IReadOnlyList<QuikAccountDetails>> DiscoverTerminalAccountsAsync(
        QuikConnectionOptions options, string board, CancellationToken ct)
    {
        await using var terminal = new QuikTradingService(options);
        if (!await terminal.ConnectedAsync(ct).ConfigureAwait(false))
            throw new TradingServiceException(new TradingError("QuikBrokerDisconnected", "QUIK не подключён к брокеру."));

        return await terminal.DiscoverAccountDetailsAsync(board, ct).ConfigureAwait(false);
    }

    /// <summary>Authenticates on a background task, then reuses one session per profile and network.</summary>
    public Task<TradingAccountSession> GetAsync(Guid profileId, CancellationToken ct = default) => Task.Run(async () =>
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
        var token = linked.Token;
        await _gate.WaitAsync(token).ConfigureAwait(false);

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await RetireCoreAsync().ConfigureAwait(false);

            lock (_sync) if (_sessions.TryGetValue(profileId, out var existing))
                return existing;

            var revision = Revision;
            var profile = FindProfile(profileId)
                ?? throw new TradingServiceException(new("ProfileMissing", "The selected account no longer exists."));
            using var credentials = profile.Exchange == "quik" ? null : _credentials.Read(profileId);

            if (profile.Exchange != "quik" && credentials is null)
                throw new TradingServiceException(new("KeysRequired", "Enter and save this account's API keys first."));

            ITradingService? client = null;

            try
            {
                client = _factory(profile, credentials);
                await client.FetchBalanceAsync(token).ConfigureAwait(false);

                lock (_sync)
                {
                    if (revision != _revision)
                    {
                        throw new TradingServiceException(new TradingError("AccountChanged",
                            "Account settings changed; select the account again."));
                    }

                    var service = new TradingAccountSession(client);
                    client = null;
                    _sessions[profileId] = service;
                    _sessionProfiles[profileId] = profile;

                    return service;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (TradingServiceException) { throw; }
            catch (Exception ex) { throw new TradingServiceException(new("ConnectionFailed", TradingErrorText.FromException(ex))); }
            finally { if (client is not null) try { await client.DisposeAsync().ConfigureAwait(false); } catch (Exception) { } }
        }
        finally { _gate.Release(); }
    }, ct);

    /// <summary>Invalidates credentials immediately, before a window can send through a stale session.</summary>
    private void CredentialsChanged(Guid id)
    {
        lock (_sync)
        {
            Interlocked.Increment(ref _revision);
            _invalidated.Add(id);

            if (_sessions.TryGetValue(id, out var service))
                service.Suspend();
        }

        _ = RetireAsync();
    }

    /// <summary>Profile changes retire affected connections; selecting an active profile leaves unchanged sessions supervised.</summary>
    private void ProfilesChanged()
    {
        Dictionary<Guid, TradingAccountProfile>? profiles = null;

        try { profiles = _profiles.Load().Profiles.ToDictionary(p => p.Id); }
        catch (Exception) { }

        lock (_sync)
        {
            Interlocked.Increment(ref _revision);

            if (profiles is not null)
            {
                foreach (var pair in _sessions)
                {
                    if (_terminalProfiles.ContainsKey(pair.Key))
                        continue;

                    if (!profiles.TryGetValue(pair.Key, out var profile) || _sessionProfiles[pair.Key] != profile)
                    {
                        _invalidated.Add(pair.Key);
                        pair.Value.Suspend();
                    }
                }
            }
        }

        _ = RetireAsync();
    }

    /// <summary>Serializes asynchronous retirement after store notifications.</summary>
    private async Task RetireAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);

        try { await RetireCoreAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    /// <summary>Disposes invalidated clients and removes all aliases to a shared retired session.</summary>
    private async Task RetireCoreAsync()
    {
        TradingAccountSession[] retired;

        lock (_sync)
        {
            retired = _sessions.Where(p => _invalidated.Contains(p.Key)).Select(p => p.Value).Distinct().ToArray();

            foreach (var id in _sessions.Where(p => retired.Contains(p.Value)).Select(p => p.Key).ToArray())
            {
                _sessions.Remove(id);
                _sessionProfiles.Remove(id);
            }

            _invalidated.Clear();
        }

        foreach (var session in retired) try { await session.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
    }

    /// <summary>Ends local supervision without canceling any exchange order.</summary>
    public async ValueTask DisposeAsync()
    {
        _disposed = true;

        if (_profiles is ITradingProfileNotifications changes)
            changes.Changed -= ProfilesChanged;
        if (_credentials is ICredentialNotifications keys)
            keys.CredentialsChanged -= CredentialsChanged;

        await _stop.CancelAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);

        try
        {
            TradingAccountSession[] sessions;

            lock (_sync)
            {
                sessions = _sessions.Values.Distinct().ToArray();
                _sessions.Clear();
                _terminalProfiles.Clear();
            }

            foreach (var session in sessions) try { await session.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
        }
        finally { _gate.Release(); }
    }
}
