using System.Windows.Input;

namespace BotView.Services.OrderBooks.Commands;

public interface ICommandInvocationHandler
{
    CommandInvocationResult Invoke(CommandInvocation invocation);
}

/// <summary>Has no transport or trading-service dependency and cannot perform a trading operation.</summary>
public sealed class StubCommandInvocationHandler : ICommandInvocationHandler
{
    /// <summary>Returns the supplied intent as a detached diagnostic result without creating exchange state.</summary>
    public CommandInvocationResult Invoke(CommandInvocation invocation) =>
        new(InvocationStatus.Stub, invocation with { Settings = invocation.Settings.Copy() });
}

/// <summary>Owns one book's gesture state; the WPF router decides whether input may reach it.</summary>
public sealed class BookCommandController
{
    private readonly BookCommandSettingsStore _store;
    private readonly ICommandInvocationHandler _handler;
    private readonly Func<(Guid? Profile, string? Account)> _account;
    private BookCommandDefinition? _mode;
    private decimal? _rulerStart;
    private BotView.Models.CommandBinding[] _bindings;

    public string Connection { get; }
    public InstrumentKey Instrument { get; }
    public InstrumentCommandSettings Settings { get; private set; }
    public CommandInvocationResult? LastResult { get; private set; }

    public string? ActiveMode => _mode?.Label;

    private Key? _held;
    public event Action? Released;

    /// <summary>Ends the current held key on focus loss even if key-up goes to another application.</summary>
    internal void ReleaseHeld()
    {
        if (_held is not null)
        {
            _held = null;
            Released?.Invoke();
        }
    }

    public event Action? Changed;
    public event Action? SettingsRequested;
    public event Action<InstrumentCommandSettings>? SlotSelected;

    /// <summary>Links connection and instrument to store, command handler and current account resolver.</summary>
    public BookCommandController(string connection, InstrumentKey instrument, BookCommandSettingsStore store,
        ICommandInvocationHandler handler, Func<(Guid? Profile, string? Account)>? account = null)
    {
        Connection = connection;
        Instrument = instrument;
        _store = store;
        _handler = handler;
        _account = account ?? (() => (null, null));
        _bindings = store.Load().Bindings;
        Settings = store.Get(connection, instrument);
    }

    /// <summary>Reloads persisted preferences after a settings dialog closes.</summary>
    public void Reload()
    {
        Reset();
        _bindings = _store.Load().Bindings;
        Settings = _store.Get(Connection, Instrument);
        Changed?.Invoke();
    }

    /// <summary>Resolves key, ignores repeat presses and captures cursor price for row commands.</summary>
    public bool KeyDown(Key key, bool repeat = false, decimal? cursor = null)
    {
        var binding = _bindings.SingleOrDefault(b => b.Enabled && b.Key == key && key != Key.None);

        if (binding is null)
            return false;

        var command = BookCommandCatalog.All.Single(d => d.Id == binding.Command);

        if (command.FuturesOnly && Instrument.Market != "futures")
            return true;
        if (repeat)
            return true;

        if (command.Id == BookCommand.InstrumentSettings)
        {
            Reset();
            SettingsRequested?.Invoke();
        }
        else if (command.Id is >= BookCommand.Volume1 and <= BookCommand.Volume5)
        {
            Save(Settings with { SelectedVolume = (int)command.Id - (int)BookCommand.Volume1 });
            SlotSelected?.Invoke(Settings);
        }
        else if (command.Id == BookCommand.QuantityUnits)
        {
            Save(Settings with { Monetary = !Settings.Monetary });
        }
        else if (command.Gesture == CommandGesture.Press)
        {
            Reset();
            if (command.Id is BookCommand.HoldLong or BookCommand.HoldShort)
            {
                if (_held.HasValue)
                    return true;

                _held = key;
            }

            Invoke(command.Id, cursor);
        }
        else
        {
            var toggleOff = _mode?.Id == command.Id;
            Reset();

            if (!toggleOff)
                _mode = command;

            Changed?.Invoke();
        }

        return true;
    }

    /// <summary>Ends held modes on physical release even when the cursor has left the ladder.</summary>
    public void KeyUp(Key key)
    {
        if (_held == key)
            ReleaseHeld();

        var binding = _mode is null ? null : _bindings.Single(b => b.Command == _mode.Id);

        if (binding?.Key == key && _mode!.Gesture is CommandGesture.HoldClick or CommandGesture.HoldWheel)
            Reset();
    }

    /// <summary>Consumes all clicks during a mode; a missing row or double click never reaches mouse trading.</summary>
    public bool Click(decimal? price, MouseButton button, int clickCount = 1)
    {
        if (_mode is null && button == MouseButton.Right)
        {
            if (price.HasValue && clickCount == 1)
                Invoke(BookCommand.TriggerEntry, price, button: button);

            return true;
        }

        if (_mode is null)
            return false;
        if (price is null || clickCount != 1 || _mode.Gesture == CommandGesture.HoldWheel)
            return true;

        var command = _mode;

        if (command.Gesture == CommandGesture.TwoPrices && _rulerStart is null)
        {
            _rulerStart = price;
            Changed?.Invoke();

            return true;
        }

        Invoke(command.Id, _rulerStart ?? price, _rulerStart is null ? null : price, button);

        if (command.Gesture is CommandGesture.ClickOnce or CommandGesture.TwoPrices)
            Reset();

        return true;
    }

    /// <summary>Consumes wheel delta while a gesture is active and routes wheel commands.</summary>
    public bool Wheel(int delta)
    {
        if (_mode is null)
            return false;
        if (_mode.Gesture == CommandGesture.HoldWheel && delta != 0)
            Invoke(_mode.Id, wheel: delta);

        return true;
    }

    /// <summary>Clears incomplete gestures without touching exchange requests or positions.</summary>
    public void Reset()
    {
        _mode = null;
        _rulerStart = null;
        Changed?.Invoke();
    }

    /// <summary>Saves settings for the current listing and notifies the view.</summary>
    private void Save(InstrumentCommandSettings settings)
    {
        _store.Put(Connection, Instrument, settings);
        Settings = settings;
        Changed?.Invoke();
    }

    /// <summary>Freezes command, price, end price, button and wheel values for the active account.</summary>
    private void Invoke(BookCommand command, decimal? price = null, decimal? endPrice = null,
        MouseButton? button = null, int? wheel = null)
    {
        var account = _account();
        var volume = (Settings.Monetary ? Settings.Budgets : Settings.Quantities)[Settings.SelectedVolume];
        LastResult = _handler.Invoke(new(command, Connection, account.Profile, account.Account, Instrument,
            Settings.Copy(), volume, price, endPrice, button, wheel));
        Changed?.Invoke();
    }
}
