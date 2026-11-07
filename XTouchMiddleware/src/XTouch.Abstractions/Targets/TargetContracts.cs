using XTouch.Abstractions;

namespace XTouch.Abstractions.Targets;

/// <summary>Adapter-specific parameter path, e.g. "ch/03/mix/fader". Opaque to the engine.</summary>
public readonly record struct ParameterAddress(string Value)
{
    public override string ToString() => Value;
    public static implicit operator ParameterAddress(string value) => new(value);
}

/// <summary>A value in the target's own representation: numeric (Number) or text (Text).</summary>
/// <summary>
/// Engine addresses for parameters of a target other than the profile's primary one are written
/// "adapterId:path" (e.g. "iot:stage-lights/power").
/// </summary>
public static class TargetAddress
{
    public static ParameterAddress Qualify(string adapterId, ParameterAddress address) => new($"{adapterId}:{address.Value}");

    public static bool TrySplit(ParameterAddress address, out string adapterId, out ParameterAddress raw)
    {
        int i = address.Value.IndexOf(':');
        if (i > 0 && i < address.Value.Length - 1 && address.Value.IndexOf('/') is var slash && (slash < 0 || slash > i))
        {
            adapterId = address.Value[..i];
            raw = new ParameterAddress(address.Value[(i + 1)..]);
            return true;
        }
        adapterId = "";
        raw = address;
        return false;
    }
}

public readonly record struct ParameterValue(double Number, string? Text = null)
{
    public static ParameterValue OfText(string text) => new(0, text);
    public override string ToString() => Text ?? Number.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
}

public abstract record TargetCommand;
public sealed record SetParameter(ParameterAddress Address, ParameterValue Value) : TargetCommand;
public sealed record QueryParameter(ParameterAddress Address) : TargetCommand;

public abstract record TargetEvent;
public sealed record ParameterChanged(ParameterAddress Address, ParameterValue Value) : TargetEvent;

/// <summary>Meter levels, linear 0..1, indexed by the adapter's meter numbering.</summary>
public sealed record MeterFrame(IReadOnlyList<float> Levels) : TargetEvent;

public enum ParameterKind { Continuous, Toggle, Text, Enum }

public sealed record CatalogParameter(string Key, string Address, ParameterKind Kind);
public sealed record CatalogChannel(string Key, string DefaultName, IReadOnlyList<CatalogParameter> Parameters);
public sealed record TargetCatalog(IReadOnlyList<CatalogChannel> Channels, IReadOnlyList<CatalogParameter> Globals)
{
    public static TargetCatalog Empty { get; } = new([], []);
}

/// <summary>Connects the engine to one controllable system (mixer, DAW, ...).</summary>
public interface ITargetAdapter : IAsyncDisposable
{
    string Id { get; }
    string DisplayName { get; }
    bool IsConnected { get; }
    TargetCatalog Catalog { get; }

    /// <summary>Runs until cancelled: connect, subscribe, receive, reconnect.</summary>
    Task RunAsync(Action<TargetEvent> sink, Action<bool> connectionChanged, CancellationToken ct);

    /// <summary>Non-blocking and thread-safe.</summary>
    void Send(TargetCommand command);

    /// <summary>Requests current values for everything in the catalog.</summary>
    void SyncAll();
}

// ----- Surface pass-through (DAW mode) -----

/// <summary>Forward a surface event unchanged to a target that speaks the surface protocol itself (a DAW).</summary>
public sealed record ForwardSurfaceEvent(SurfaceEvent Event) : TargetCommand;

/// <summary>Ask a pass-through target to re-send everything it last told the surface (used after switching profiles).</summary>
public sealed record RequestSurfaceImage : TargetCommand;

/// <summary>Feedback a DAW sent for the surface, already decoded from Mackie Control.</summary>
public abstract record SurfaceFeedback : TargetEvent;
public sealed record FaderFeedback(int Strip, double Value) : SurfaceFeedback;
public sealed record LedFeedback(int Note, LedState State) : SurfaceFeedback;
public sealed record RingFeedback(int Strip, RingState Ring) : SurfaceFeedback;
public sealed record MeterFeedback(int Strip, int Level) : SurfaceFeedback;
/// <summary>LCD text at an offset into the 112-character buffer (0–55 top line, 56–111 bottom line).</summary>
public sealed record LcdFeedback(int Offset, string Text) : SurfaceFeedback;
public sealed record LcdColorFeedback(IReadOnlyList<LcdColor> Colors) : SurfaceFeedback;
/// <summary>One 7-segment character; Index as in SurfaceState.Display (0–1 assignment, 2–11 timecode).</summary>
public sealed record DisplayFeedback(int Index, char Character, bool Dot) : SurfaceFeedback;
