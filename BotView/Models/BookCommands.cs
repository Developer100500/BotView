using System.Windows.Input;

namespace BotView.Models;

public enum BookCommand
{
    InstrumentSettings, Volume1, Volume2, Volume3, Volume4, Volume5, QuantityUnits,
    ClosePosition, CancelLimits, CancelStops, BestBuy, BestSell, MarketBuy, MarketSell,
    ReversePosition, Interrupt, Protection, Trailing, StopOrder, CloseHeld, CloseOnce,
    FirstVolume, Level, SignalLevel, DeleteLevels, FastScroll, PriceStepWheel,
    IncreaseStep, DecreaseStep, DisplayUnits, Ruler, MarketData, AllMarketData,
    ExpandBook, NextFuture, PreviousFuture,
    Center, Orders, Manual, CancelAll, Flatten, TakeProfit, StopLoss, HoldLong, HoldShort, TriggerEntry
}

public enum CommandGesture { Press, HoldClick, ClickOnce, HoldWheel, TwoPrices }

public enum DistanceUnit { Ticks, Percent }

public enum ExecutionLocation { Application, Server }

public enum VolumeSource { Position, WorkingVolume }

public enum ProtectionPlacement { Manual, Automatic }

public enum StopExecution { Market, Limit }

public enum RulerUnit { Price, Ticks, Percent, Volume }

public enum MarketDataScope { Connection, AllConnections }

public sealed record BookCommandDefinition(BookCommand Id, string Label, Key Key,
    CommandGesture Gesture = CommandGesture.Press, bool FuturesOnly = false, bool Fixed = false);

public sealed record CommandBinding(BookCommand Command, Key Key, bool Enabled);

public sealed record ProtectionSettings
{
    public bool Enabled { get; init; }
    public ProtectionPlacement Placement { get; init; }
    public decimal? Distance { get; init; }
    public DistanceUnit Unit { get; init; }
    public ExecutionLocation Location { get; init; }
    public VolumeSource Volume { get; init; }
}

public sealed record TrailingSettings
{
    public bool Enabled { get; init; }
    public decimal? Distance { get; init; }
    public decimal? Step { get; init; }
    public decimal Activation { get; init; }
    public DistanceUnit Unit { get; init; }
}

public sealed record StopEntrySettings
{
    public OrderSide Side { get; init; }
    public StopExecution Execution { get; init; }
    public decimal? TriggerPrice { get; init; }
    public decimal? LimitPrice { get; init; }
    public decimal? Offset { get; init; }
    public VolumeSource Volume { get; init; } = VolumeSource.WorkingVolume;
    public ExecutionLocation Location { get; init; } = ExecutionLocation.Server;
}

public sealed record InstrumentCommandSettings
{
    /// <summary>Five working-volume presets in base units or contracts; empty slots stay null.</summary>
    public decimal?[] Quantities { get; init; } = new decimal?[5];

    /// <summary>Five working-volume presets in quote currency when Monetary is true.</summary>
    public decimal?[] Budgets { get; init; } = new decimal?[5];

    /// <summary>Zero-based index of the active preset in Quantities or Budgets.</summary>
    public int SelectedVolume { get; init; }

    /// <summary>True when the active preset comes from Budgets instead of Quantities.</summary>
    public bool Monetary { get; init; }

    /// <summary>Allows BotView to place local QUIK stop-loss and take-profit protection.</summary>
    public bool AllowLocalQuikProtection { get; init; }
    public ProtectionSettings StopLoss { get; init; } = new();
    public ProtectionSettings TakeProfit { get; init; } = new();
    public TrailingSettings Trailing { get; init; } = new();
    public TrailingSettings ProfitTrailing { get; init; } = new();
    public StopEntrySettings Stop { get; init; } = new();
    public PositionSide ClosingSide { get; init; }
    public VolumeSource ClosingVolume { get; init; }
    public bool FirstVolumeWorkingLimit { get; init; } = true;
    public bool FirstVolumePositionLimit { get; init; } = true;
    public string LevelLabel { get; init; } = "";
    public string LevelColor { get; init; } = "#FBBF24";
    public bool SignalNotification { get; init; } = true;
    public int FastScrollSteps { get; init; } = 30;
    public int StepIncrement { get; init; } = 5;
    public RulerUnit RulerUnits { get; init; }
    public string MarketDataSource { get; init; } = "";
    public MarketDataScope MarketDataScope { get; init; }

    /// <summary>Returns the active preset, or null when that slot is empty.</summary>
    public decimal? GetVolume() =>
        (Monetary ? Budgets : Quantities)[SelectedVolume];

    /// <summary>Copies mutable preset arrays before a settings document or invocation leaves its owner.</summary>
    public InstrumentCommandSettings Copy() => this with
    {
        Quantities = (decimal?[])Quantities.Clone(),
        Budgets = (decimal?[])Budgets.Clone()
    };
}

public sealed record InstrumentSettingsEntry(string Connection, InstrumentKey Instrument, InstrumentCommandSettings Settings);

public sealed record BookCommandDocument(int Version, CommandBinding[] Bindings, InstrumentSettingsEntry[] Instruments)
{
    public TrailingSettings? GlobalStop { get; init; }
    public TrailingSettings? GlobalProfit { get; init; }
    public string[] Conflicts { get; init; } = [];
}

public sealed record CommandInvocation(BookCommand Command, string Connection, Guid? ProfileId,
    string? AccountId, InstrumentKey Instrument, InstrumentCommandSettings Settings, decimal? Volume,
    decimal? Price = null, decimal? EndPrice = null, MouseButton? Button = null, int? WheelDelta = null);

public enum InvocationStatus { Stub, Local, Pending, Unsupported }

public sealed record CommandInvocationResult(InvocationStatus Status, CommandInvocation Invocation,
    string Message = "Заглушка: действие не выполнено");
