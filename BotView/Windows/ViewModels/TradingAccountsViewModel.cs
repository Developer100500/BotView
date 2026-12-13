using System.Collections.ObjectModel;
using System.ComponentModel;
using BotView.Services;
using BotView.Models;
using BotView.Configuration;
using BotView.Services.Integrations.Quik;
using System.Diagnostics;

namespace BotView.ViewModels;

/// <summary>
/// A trading environment option.
/// </summary>
/// <param name="Environment">Testnet or Mainnet (demo vs live trading).</param>
/// <param name="Label">The label to display in the UI.</param>
public sealed record TradingEnvironmentOption(TradingEnvironment Environment, string Label);

/// <summary>
/// Profile + credentials + verification status.
/// </summary>
public sealed class TradingAccountItem : INotifyPropertyChanged
{
    /// <summary> Constructs a new trading account item. </summary>
    /// <param name="Profile">The trading account profile.</param>
    /// <param name="HasCredentials">Whether the account has credentials.</param>
    /// <param name="IsActive">Whether the account is chosen for the exchange.</param>
    public TradingAccountItem(TradingAccountProfile profile, bool hasCredentials)
    {
        Profile = profile;
        HasCredentials = hasCredentials;
        IsActive = profile.Environment == TradingEnvironment.Testnet;
    }

    public TradingAccountProfile Profile { get; private set; }
    public bool HasCredentials { get; private set; }
    public bool IsActive { get; private set; }
    public bool IsChecking { get; private set; }
    public AccountVerificationResult? Result { get; private set; }

    public string DisplayName => Profile.DisplayName;

    public string EnvironmentText
    {
        get
        {
            if (Profile.Exchange == "quik")
                return "Сервер выбран в терминале QUIK";

            return Profile.Environment == TradingEnvironment.Testnet ? "Testnet" : "Mainnet";
        }
    }

    public string Status
    {
        get
        {
            if (IsChecking)
                return "Verifying…";

            if (!HasCredentials && Profile.Exchange != "quik")
                return "Keys required";

            if (Result is null)
                return "Not verified";

            return Result.Connected ? "Connected" : "Error";
        }
    }

    public string ActiveText => IsActive ? "Selected for exchange" : "";

    public string PermissionText => $"Trading: {Permission(Result?.Permissions.CanTrade)} · Withdrawals: {Permission(Result?.Permissions.CanWithdraw)}";

    public event PropertyChangedEventHandler? PropertyChanged;

    private static string Permission(bool? value) => value switch { true => "allowed", false => "denied", _ => "unknown" };

    internal void Update(TradingAccountProfile profile, bool hasCredentials, bool reset)
    {
        Profile = profile;
        HasCredentials = hasCredentials;

        if (reset)
            Result = null;

        Notify();
    }

    internal void SetActive(bool active)
    {
        IsActive = active;
        Notify();
    }

    internal void SetChecking(bool checking)
    {
        IsChecking = checking;
        Notify();
    }

    internal void SetResult(AccountVerificationResult result)
    {
        Result = result;
        Notify();
    }

    private void Notify() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}

public sealed class TradingAccountsViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly ITradingAccountStore _store;
    private readonly ICredentialStore _credentials;
    private readonly IAccountConnectionVerifier _verifier;
    private Dictionary<string, Guid> _active = new();
    private CancellationTokenSource? _request;
    private TradingAccountItem? _checkingItem;
    private int _requestVersion;
    private bool _disposed;
    private bool _storageAvailable = true;
    private TradingAccountItem? _selected;
    private string _name = "";
    private string _exchange = "binance";
    private TradingEnvironment _environment = TradingEnvironment.Testnet;
    private string _message = "Add an account profile or select an existing one.";
    private bool _hasCredentialInput; // whether the user has entered any credentials in the input fields
    private bool _hasCompleteCredentials; // all required credentials have been entered
    private string _quikHost = "127.0.0.1";
    private int _quikPort = 34130;
    private string _quikPortText = "34130";
    private QuikAccountDetails? _selectedQuikAccountDetails;
    private CancellationTokenSource? _accountDetailsRequest;

    public TradingAccountsViewModel(
        ITradingAccountStore store,
        ICredentialStore credentials,
        IAccountConnectionVerifier verifier)
    {
        _store = store;
        _credentials = credentials;
        _verifier = verifier;
        NewCommand = new RelayCommand(BeginNew);
        DeleteCommand = new RelayCommand(_ => DeleteSelected(), _ => CanModifySelected);
        ActivateCommand = new RelayCommand(_ => ActivateSelected(), _ => CanModifySelected);
        VerifyCommand = new RelayCommand(_ => VerifySelectedAsync(),
                _ => !_disposed && _request is null && (_selected?.HasCredentials == true || _selected?.Profile.Exchange == "quik"));
        LoadQuikAccountDetailsCommand = new RelayCommand(_ => LoadQuikAccountDetailsAsync(), _ => IsQuik && !IsBusy);
        CancelCommand = new RelayCommand(_ => CancelVerification(), _ => IsBusy);

        try
        {
            var settings = _store.Load();
            _active = new Dictionary<string, Guid>(settings.ActiveProfiles);

            foreach (var profile in settings.Profiles)
            {
                var item = new TradingAccountItem(profile, profile.Exchange != "quik" && _credentials.Contains(profile.Id));
                item.SetActive(_active.GetValueOrDefault(profile.Exchange) == profile.Id);
                Profiles.Add(item);
            }

            SelectedAccount = Profiles.FirstOrDefault();
        }
        catch (Exception)
        {
            _storageAvailable = false;
            _message = "Could not read account profiles or saved keys. Saving is disabled to avoid overwriting settings.";
        }
    }

    public ObservableCollection<TradingAccountItem> Profiles { get; } = new();
    public ExchangeOption[] Exchanges { get; } = [new("binance", "Binance"), new("bybit", "Bybit"), new("quik", "QUIK / Мосбиржа")];
    public TradingEnvironmentOption[] Environments { get; } = [
        new(TradingEnvironment.Testnet, "Testnet"),
        new(TradingEnvironment.Production, "Mainnet")
    ];

    public TradingAccountItem? SelectedAccount
    {
        get => _selected;
        set
        {
            if (ReferenceEquals(_selected, value))
                return;

            CancelVerification();
            _selected = value;
            _name = value?.Profile.Name ?? "";
            _exchange = value?.Profile.Exchange ?? "binance";
            _environment = value?.Profile.Environment ?? TradingEnvironment.Testnet;
            _market = value?.Profile.Market ?? TradingMarket.CryptoSpot;
            AvailableQuikAccountDetails.Clear();

            if (value?.Profile.Quik is { } route)
            {
                _quikHost = route.Host;
                _quikPort = route.Port;
                _quikPortText = route.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
                _selectedQuikAccountDetails = new(route.FirmId, route.ClientCode, route.TradeAccount, route.LimitKind,
                    _market == TradingMarket.MoexFutures ? "SPBFUT" : "TQBR");
                AvailableQuikAccountDetails.Add(_selectedQuikAccountDetails);
            }
            else _selectedQuikAccountDetails = null;

            ResetEditor();
            _message = value is null ? "New account profile." : value.Result?.Message ?? "Profile selected. Verify the connection manually.";
            Notify();
        }
    }

    /// <summary>The name of the account profile.</summary>
    public string Name
    {
        get => _name; set
        {
            _name = value;
            Notify();
        }
    }

    public string Exchange
    {
        get => _exchange;
        set
        {
            if (!IsNewProfile || !Exchanges.Any(e => e.Id == value))
                return;

            _exchange = value;
            _market = IsQuik ? TradingMarket.MoexShares : TradingMarket.CryptoSpot;

            if (IsQuik)
                _environment = TradingEnvironment.Production;

            if (IsQuik)
            {
                try
                {
                    var options = QuikConnectionOptions.Load();
                    _quikHost = options.Host;
                    _quikPort = options.Port;
                    _quikPortText = options.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or System.Text.Json.JsonException) { }
            }

            Notify();
        }
    }

    /// <summary>The environment to apply when the new or existing profile is saved.</summary>
    public TradingEnvironment Environment
    {
        get => _environment;
        set
        {
            if (Enum.IsDefined(value))
            {
                _environment = value;
                Notify();
            }
        }
    }

    private TradingMarket _market;

    public TradingMarket[] Markets => IsQuik ? [TradingMarket.MoexShares, TradingMarket.MoexFutures, TradingMarket.MoexBonds] : [TradingMarket.CryptoSpot, TradingMarket.UsdtFutures];

    /// <summary>The market to apply when the new or existing profile is saved.</summary>
    public TradingMarket Market
    {
        get => _market;
        set
        {
            if (Enum.IsDefined(value))
            {
                _market = value;
                Notify();
            }
        }
    }

    public bool IsNewProfile => _selected is null;

    public bool IsQuik => Exchange == "quik";

    public bool UsesApiKeys => !IsQuik;

    public ObservableCollection<QuikAccountDetails> AvailableQuikAccountDetails { get; } = [];
    public RelayCommand LoadQuikAccountDetailsCommand { get; }

    public string QuikHost
    {
        get => _quikHost; set
        {
            if (_quikHost == value)
                return;

            _accountDetailsRequest?.Cancel();
            _quikHost = value;
            _selectedQuikAccountDetails = null;
            AvailableQuikAccountDetails.Clear();
            Notify();
        }
    }

    public int QuikPort => _quikPort;

    public string QuikPortText
    {
        get => _quikPortText;
        set
        {
            if (_quikPortText == value)
                return;

            _accountDetailsRequest?.Cancel();
            _quikPortText = value;
            _quikPort = int.TryParse(value, out var port) ? port : 0;
            _selectedQuikAccountDetails = null;
            AvailableQuikAccountDetails.Clear();
            Notify();
        }
    }

    public QuikAccountDetails? SelectedQuikAccountDetails
    {
        get => _selectedQuikAccountDetails; set
        {
            _selectedQuikAccountDetails = value;
            Notify();
        }
    }

    public bool IsBusy => _request is not null || _accountDetailsRequest is not null;

    public bool CanSave
    {
        get
        {
            if (_disposed || !_storageAvailable || IsBusy || string.IsNullOrWhiteSpace(Name))
                return false;

            if (IsQuik)
            {
                return !string.IsNullOrWhiteSpace(QuikHost)
                    && QuikPort is >= 1 and <= 65534
                    && SelectedQuikAccountDetails is not null
                    && MoexMarkets.Boards.Any(board => board.Value == Market &&
                        MoexMarkets.HasBoard(SelectedQuikAccountDetails.Classes, board.Key));
            }

            return IsNewProfile ? _hasCompleteCredentials : !_hasCredentialInput || _hasCompleteCredentials;
        }
    }

    private bool CanModifySelected => !_disposed && _storageAvailable && !IsBusy && _selected is not null;

    public bool CanReplaceCredentials => !IsQuik && !_disposed && !IsBusy && _selected is not null;

    public string Message => _message;

    public string CredentialStatus
    {
        get
        {
            if (IsQuik)
                return "QUIK: ключи не нужны. Выберите счёт и вид лимитов; доступ только на чтение.";

            return _selected?.HasCredentials == true
                ? "Keys are saved. Enter both values to replace them."
                : "Enter the API key and secret to save them.";
        }
    }

    public string SelectedPermissions => _selected?.PermissionText ?? "Trading: unknown · Withdrawals: unknown";

    public string WithdrawalNotice => _selected?.Result?.Permissions.CanWithdraw == true
        ? "This key has withdrawal permission. Create a separate key without this permission for trading." : "";

    public RelayCommand NewCommand { get; }
    public RelayCommand DeleteCommand { get; }
    public RelayCommand ActivateCommand { get; }
    public RelayCommand VerifyCommand { get; }
    public RelayCommand CancelCommand { get; }
    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? EditorResetRequested;

    /// <summary>Loads account details from the terminal for the user to select.</summary>
    private async Task LoadQuikAccountDetailsAsync()
    {
        using var request = new CancellationTokenSource();
        var host = QuikHost.Trim();
        var port = QuikPort;
        _accountDetailsRequest = request;
        Notify();

        try
        {
            await using var client = new QuikTradingService(new QuikConnectionOptions { Host = host, Port = port });

            if (!await client.ConnectedAsync(request.Token))
                throw new InvalidOperationException("QUIK не подключён к брокеру.");

            var accountDetails = await client.DiscoverAccountDetailsAsync(request.Token);

            if (_disposed || request.IsCancellationRequested || !IsQuik || host != QuikHost.Trim() || port != QuikPort)
            {
                Debug.WriteLine("Error at loading QUIK account details in LoadQuikAccountDetailsAsync()");

                return;
            }

            AvailableQuikAccountDetails.Clear();
            _selectedQuikAccountDetails = null;

            foreach (var details in accountDetails)
                AvailableQuikAccountDetails.Add(details);

            _message = accountDetails.Count == 0 ? "QUIK не вернул реквизиты торговых счетов."
                                                 : "Выберите фирму, счёт, клиентский код и вид лимитов.";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { if (!_disposed) _message = $"QUIK: {ex.Message}"; }
        finally
        {
            _accountDetailsRequest = null;

            if (!_disposed)
                Notify();
        }
    }

    public void SetCredentialInputState(bool hasAny, bool complete)
    {
        _hasCredentialInput = hasAny;
        _hasCompleteCredentials = complete;
        Notify();
    }

    public void ReportInvalidCredentials()
    {
        _message = "API key and API secret must not be empty or contain only whitespace.";
        Notify();
    }

    ///<summary> Creates a new account profile and resets the editor.</summary>
    public void BeginNew()
    {
        if (_disposed)
            return;

        CancelVerification();

        _selected = null;
        _name = "";
        _exchange = "binance";
        _environment = TradingEnvironment.Testnet;
        _market = TradingMarket.CryptoSpot;
        _message = "New account profile.";

        ResetEditor();
        Notify();
    }

    /// <summary>The view supplies masked input only for this operation;
    /// it is never stored in the view model. Saves the profile to storage.</summary>
    public void Save(AccountCredentials? replacement)
    {
        if (!CanSave || !IsQuik && (IsNewProfile && replacement is null || _hasCredentialInput && replacement is null))
            return;

        var quik = IsQuik ? new QuikAccountOptions(QuikHost.Trim(), QuikPort, SelectedQuikAccountDetails!.Firm, SelectedQuikAccountDetails.Client,
            SelectedQuikAccountDetails.Account, SelectedQuikAccountDetails.LimitKind) : null;

        var connectionChanged = _selected is { } existing
            && (existing.Profile.Market != Market || existing.Profile.Environment != Environment || existing.Profile.Quik != quik);
        var profile = _selected is { } selected
            ? selected.Profile with { Name = Name.Trim(), Market = Market, Environment = Environment, Quik = quik }
            : new TradingAccountProfile(Guid.NewGuid(), Name.Trim(), Exchange, Environment, Market, quik);
        var profiles = Profiles.Select(p => p.Profile.Id == profile.Id ? profile : p.Profile).ToList();

        if (_selected is null)
            profiles.Add(profile);

        try
        {
            var previousSettings = new TradingAccountsSettings(
                Profiles.Select(p => p.Profile).ToArray(), new Dictionary<string, Guid>(_active));

            _store.Save(new(profiles, _active));

            try
            {
                if (replacement is not null)
                {
                    _credentials.Write(profile.Id, replacement);
                }
            }
            catch
            {
                // Restore profile metadata when the credential provider rejects the write.
                _store.Save(previousSettings);

                throw;
            }

            var hasCredentials = replacement is not null || _selected?.HasCredentials == true;

            if (_selected is null)
            {
                var item = new TradingAccountItem(profile, hasCredentials);
                Profiles.Add(item);
                SelectedAccount = item;
            }
            else
            {
                _selected.Update(profile, hasCredentials, replacement is not null || connectionChanged);
                ResetEditor();
            }

            _message = replacement is null ? "Profile saved." : "Profile and keys saved.";
        }
        catch (Exception) { _message = "Could not save the profile or keys. Check access to account settings and credential storage."; }

        Notify();
    }

    /// <summary>Removes profile keys and restores metadata if the credential provider rejects deletion.</summary>
    public void DeleteSelected()
    {
        if (!CanModifySelected)
            return;

        var item = _selected!;
        var active = new Dictionary<string, Guid>(_active);

        if (active.GetValueOrDefault(item.Profile.Exchange) == item.Profile.Id)
            active.Remove(item.Profile.Exchange);

        try
        {
            var previousSettings = new TradingAccountsSettings(
                Profiles.Select(p => p.Profile).ToArray(), new Dictionary<string, Guid>(_active));

            _store.Save(new(Profiles.Where(p => p != item).Select(p => p.Profile).ToArray(), active));

            try
            {
                if (item.Profile.Exchange != "quik")
                    _credentials.Delete(item.Profile.Id);
            }
            catch
            {
                _store.Save(previousSettings);

                throw;
            }

            _active = active;
            Profiles.Remove(item);
            BeginNew();
            _message = "Profile and keys deleted.";
        }
        catch (Exception) { _message = "Could not delete the profile or keys. Check access to account settings and credential storage."; }

        Notify();
    }

    /// <summary> Selects the current account for the exchange. </summary>
    public void ActivateSelected()
    {
        if (!CanModifySelected)
            return;

        var profile = _selected!.Profile;
        var active = new Dictionary<string, Guid>(_active) { [profile.Exchange] = profile.Id };

        try
        {
            _store.Save(new(Profiles.Select(p => p.Profile).ToArray(), active));
            _active = active;

            foreach (var item in Profiles) item.SetActive(active.GetValueOrDefault(item.Profile.Exchange) == item.Profile.Id);

            _message = "Profile selected. New order books use this account's network.";
        }
        catch (Exception) { _message = "Could not save the selected account."; }

        Notify();
    }

    /// <summary>Loads saved keys and verifies access without exposing credential provider errors.</summary>
    public async Task VerifySelectedAsync()
    {
        if (_disposed || _request is not null || _selected is null)
            return;

        var item = _selected;
        AccountCredentials? credentials;

        try
        {
            credentials = item.Profile.Exchange == "quik" ? null : _credentials.Read(item.Profile.Id);
        }
        catch (Exception)
        {
            _message = "Could not read saved keys. Check access to credential storage.";
            Notify();

            return;
        }

        using var ownedCredentials = credentials;

        if (credentials is null && item.Profile.Exchange != "quik")
        {
            _message = "Saved keys were not found. Enter and save them again.";
            Notify();

            return;
        }

        using var request = new CancellationTokenSource();
        var version = ++_requestVersion;
        _request = request;
        _checkingItem = item;
        item.SetChecking(true);
        _message = "Verifying account access…";

        Notify();

        try
        {
            var result = await _verifier.VerifyAsync(item.Profile, credentials, request.Token);

            if (!_disposed && version == _requestVersion && !request.IsCancellationRequested && ReferenceEquals(item, _selected))
            {
                item.SetResult(result);
                _message = result.Message;
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!_disposed && version == _requestVersion)
            {
                var result = new AccountVerificationResult(false, new(), "Could not verify the account connection.");
                item.SetResult(result);
                _message = result.Message;
            }
        }
        finally
        {
            if (ReferenceEquals(_request, request))
            {
                item.SetChecking(false);
                _request = null;
                _checkingItem = null;
            }

            if (!_disposed)
                Notify();
        }
    }

    public void CancelVerification()
    {
        _accountDetailsRequest?.Cancel();
        ++_requestVersion;
        var request = _request;
        _request = null;
        _checkingItem?.SetChecking(false);
        _checkingItem = null;
        request?.Cancel();

        if (request is not null)
            _message = "Verification canceled.";
        if (!_disposed)
            Notify();
    }

    private void ResetEditor()
    {
        _hasCredentialInput = false;
        _hasCompleteCredentials = false;
        EditorResetRequested?.Invoke(); // Clears the API key and secret input fields.
    }

    private void Notify()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        DeleteCommand.RaiseCanExecuteChanged();
        ActivateCommand.RaiseCanExecuteChanged();
        VerifyCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
        LoadQuikAccountDetailsCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _accountDetailsRequest?.Cancel();
        CancelVerification();
        ResetEditor();
    }
}
