namespace XTouch.Targets.Daw;

public enum DawTransportKind
{
    /// <summary>Two virtual MIDI 1.0 ports shared with the DAW (loopMIDI, Windows loopbacks, macOS virtual ports).</summary>
    Midi,
    /// <summary>In memory (tests, simulator).</summary>
    Virtual,
    /// <summary>Windows MIDI Services: the service hosts its own MIDI device (<see cref="DawOptions.DeviceName"/>).</summary>
    WindowsMidiServices,
}

/// <summary>Configuration section "Targets:Daw".</summary>
public sealed class DawOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>"Midi" = virtual MIDI ports shared with the DAW; "Virtual" = in-memory (tests, simulator).</summary>
    public DawTransportKind Transport { get; set; } = DawTransportKind.Midi;

    /// <summary>Windows MIDI Services: name of the MIDI device the service creates for the DAW.</summary>
    public string DeviceName { get; set; } = "X-Touch Middleware";

    /// <summary>Port the middleware writes to and the DAW reads from (DAW: Mackie Control INPUT).</summary>
    public string ToDawPort { get; set; } = "XTM Surface";

    /// <summary>Port the DAW writes to and the middleware reads from (DAW: Mackie Control OUTPUT).</summary>
    public string FromDawPort { get; set; } = "XTM Feedback";

    /// <summary>
    /// Create the two ports automatically where the OS allows it: macOS, and Windows with Windows MIDI Services
    /// (as MIDI 1.0 loopbacks, so loopMIDI is not needed). Otherwise create them with loopMIDI.
    /// </summary>
    public bool CreateVirtualPorts { get; set; } = true;

    /// <summary>Switch the surface to <see cref="Profile"/> when a DAW starts talking, and back when it closes.</summary>
    public bool AutoSwitch { get; set; } = true;

    /// <summary>Profile used while a DAW is connected (a "Passthrough" profile).</summary>
    public string Profile { get; set; } = "daw-mcu";

    /// <summary>For DAWs that are not recognized by process name: consider the link gone after this much MIDI silence.</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Extra DAWs to recognize: "Display Name=process*;other-process".</summary>
    public List<string> KnownDaws { get; set; } = [];

    /// <summary>Run a built-in simulated DAW (implies the Virtual transport). For trying DAW mode without a DAW.</summary>
    public bool Simulator { get; set; }
}
