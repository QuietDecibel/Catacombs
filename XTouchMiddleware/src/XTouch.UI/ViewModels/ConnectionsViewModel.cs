using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using XTouch.Contracts;
using XTouch.UI.Services;

namespace XTouch.UI.ViewModels;

public sealed record ConnectionRow(string Name, string Detail, bool Ok);

/// <summary>One place that shows what the middleware is connected to: surface, DAW, mixer, IoT and IP controllers.</summary>
public sealed partial class ConnectionsViewModel : ObservableObject
{
    private readonly IServiceClient _client;
    private int _refreshing;

    public ObservableCollection<ConnectionRow> Rows { get; } = [];
    public ObservableCollection<string> DetectedDaws { get; } = [];
    public ObservableCollection<string> ControlClients { get; } = [];

    [ObservableProperty] private string _modeText = "";
    [ObservableProperty] private bool _dawLinked;
    [ObservableProperty] private string _dawTitle = "No DAW connected";
    [ObservableProperty] private string _dawPorts = "";
    [ObservableProperty] private string _dawDetail = "";
    [ObservableProperty] private string? _dawHint;
    [ObservableProperty] private string _message = "";

    /// <summary>Per-DAW setup steps for pointing the DAW's Mackie Control at the middleware ports.</summary>
    public IReadOnlyList<ConnectionRow> DawSetup { get; } =
    [
        new("SpeakUp", "Settings → Control surface: tick \"Connect to a control surface\" (input XTM Surface, output XTM Feedback) and press Apply. SpeakUp then appears here as the connected DAW.", true),
        new("Your own DAW (Windows MIDI Services)", "With the DAW connection set to the X-Touch Middleware device, open the endpoint named \"X-Touch Middleware\" and speak Mackie Control on group 1 (MIDI 1.0 messages). Otherwise use the XTM Surface / XTM Feedback ports as below.", true),
        new("REAPER", "Preferences → Control/OSC/web → Add → Mackie Control Universal. MIDI input: XTM Surface, MIDI output: XTM Feedback.", true),
        new("Cubase / Nuendo", "Studio → Studio Setup → + → Mackie Control. MIDI Input: XTM Surface, MIDI Output: XTM Feedback.", true),
        new("Studio One", "Options → External Devices → Add → Mackie → Control. Receive From: XTM Surface, Send To: XTM Feedback.", true),
        new("Ableton Live", "Settings → Link, Tempo & MIDI → Control Surface: MackieControl. Input: XTM Surface, Output: XTM Feedback.", true),
        new("Logic Pro", "Control Surfaces → Setup → New → Install → Mackie Control. Output Port: XTM Feedback, Input Port: XTM Surface.", true),
        new("Bitwig Studio", "Settings → Controllers → Add → Mackie → Mackie Control. Input: XTM Surface, Output: XTM Feedback.", true),
        new("Pro Tools", "Pro Tools talks HUI rather than Mackie Control. HUI is not supported yet.", false),
        new("FL Studio", "Options → MIDI Settings: enable XTM Surface as input with controller type Mackie Control Universal; set its port number and give XTM Feedback the same port number.", true),
    ];

    public ConnectionsViewModel(IServiceClient client) => _client = client;

    [RelayCommand]
    public async Task Refresh()
    {
        if (!_client.IsConnected || Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        try
        {
            if (await _client.GetConnectionsAsync() is { } c) UiThread.Post(() => Apply(c));
        }
        catch (Exception ex)
        {
            UiThread.Post(() => Message = ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _refreshing, 0);
        }
    }

    public void Apply(ConnectionsDto c)
    {
        Message = "";
        ModeText = c.Mode == "Passthrough"
            ? $"DAW mode: the DAW drives the X-Touch (profile \"{c.ActiveProfile}\")"
            : $"Mixer mode: profile \"{c.ActiveProfile}\"";

        var d = c.Daw;
        DawLinked = d.LinkActive;
        DawTitle = d.LinkActive ? $"Connected to {d.ActiveDaw ?? "a DAW"}" : d.DetectedDaws.Count > 0 ? $"{string.Join(", ", d.DetectedDaws)} running, not linked" : "No DAW connected";
        DawPorts = d.Transport == "WindowsMidiServices"
            ? $"MIDI device for the DAW: {d.ToDawPort}   ·   {(d.PortsOpen ? "created (Windows MIDI Services)" : "not created")}"
            : $"DAW Mackie Control input: {d.ToDawPort}   ·   output: {d.FromDawPort}   ·   ports {(d.PortsOpen ? "open" : "not found")}";
        DawDetail = !d.Enabled ? "DAW support is off" : string.Join("   ·   ", new[]
        {
            d.Transport == "Simulator" ? "simulated DAW" : null,
            d.Handshake ? "handshake done" : null,
            d.LastMessage is { } t ? $"last message {t.ToLocalTime():HH:mm:ss}" : "no messages yet",
            d.AutoSwitch ? $"switches to \"{d.DawProfile}\" automatically" : "automatic switching off",
        }.Where(x => x is not null));
        DawHint = d.Hint ?? d.PortError;
        Replace(DetectedDaws, d.DetectedDaws);

        var rows = new List<ConnectionRow>
        {
            new("X-Touch", c.Surface.Connected ? $"{c.Surface.Port} ({c.Surface.Transport})" : c.Surface.Error ?? $"not connected ({c.Surface.Transport})", c.Surface.Connected),
        };
        rows.AddRange(c.Targets.Select(t => new ConnectionRow(t.Id.ToUpperInvariant() switch { "X32" => "Mixer", "IOT" => "IoT", "DAW" => "DAW", var x => x }, t.DisplayName, t.Connected)));
        if (c.IotDevices > 0) rows.Add(new ConnectionRow("IoT devices", $"{c.IotDevicesOnline} of {c.IotDevices} online", c.IotDevicesOnline == c.IotDevices));
        Replace(Rows, rows);

        Replace(ControlClients, c.ControlClients.Count == 0
            ? ["No IP controllers connected"]
            : c.ControlClients.Select(x => $"{x.Protocol}  {x.Address}  (since {x.Since.ToLocalTime():HH:mm})"));
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        var list = items.ToList();
        if (target.SequenceEqual(list)) return;
        target.Clear();
        foreach (var i in list) target.Add(i);
    }
}
