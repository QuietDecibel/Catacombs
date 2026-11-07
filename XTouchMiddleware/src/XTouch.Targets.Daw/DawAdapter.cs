using Melanchall.DryWetMidi.Multimedia;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using XTouch.Abstractions;
using XTouch.Abstractions.Targets;
using XTouch.Surface;
using XTouch.Surface.Mcu;
using XTouch.Surface.Transport;
using static XTouch.Abstractions.Mcu.McuConstants;

namespace XTouch.Targets.Daw;

public sealed record DawStatus(
    bool Enabled, string Transport, string ToDawPort, string FromDawPort,
    bool PortsOpen, string? PortError, bool LinkActive, DateTimeOffset? LastMessage, bool Handshake,
    IReadOnlyList<string> DetectedDaws, string? ActiveDaw, string? Hint);

/// <summary>
/// The "daw" target: the middleware poses as a Mackie Control surface to a DAW over a pair of virtual MIDI ports.
/// Surface input is forwarded to the DAW; the DAW's feedback (faders, LEDs, LCD, meters, timecode) is decoded,
/// kept as an image for replay, and handed to the engine as <see cref="SurfaceFeedback"/>.
/// </summary>
public sealed class DawAdapter : ITargetAdapter
{
    public const string AdapterId = "daw";
    private static readonly TimeSpan MeterHold = TimeSpan.FromMilliseconds(300);

    private readonly DawOptions _opt;
    private readonly ILogger<DawAdapter> _log;
    private readonly IMidiTransport _transport;
    private readonly DawDetector _detector;
    private readonly Lock _gate = new();
    private readonly List<VirtualDevice> _virtualPorts = [];

    // Image of everything the DAW told the surface, replayed when DAW mode is (re)activated.
    private readonly double[] _faders = new double[SurfaceState.FaderCount];
    private readonly LedState[] _leds = new LedState[SurfaceState.LedCount];
    private readonly RingState[] _rings = new RingState[Strips];
    private readonly char[] _lcd = Enumerable.Repeat(' ', LcdLineLength * 2).ToArray();
    private LcdColor[]? _colors;
    private readonly char[] _display = Enumerable.Repeat(' ', SevenSegDigits).ToArray();
    private readonly bool[] _dots = new bool[SevenSegDigits];
    private readonly int[] _meters = new int[Strips];
    private readonly DateTime[] _meterUpdated = new DateTime[Strips];

    private Action<TargetEvent>? _sink;
    private Action<bool>? _connectionChanged;
    private volatile bool _linkActive;
    private volatile bool _handshake;
    private bool _sawDawProcess;
    private DateTime _lastRx = DateTime.MinValue;
    private IReadOnlyList<string> _detected = [];

    public DawAdapter(IOptions<DawOptions> options, ILogger<DawAdapter> log, ILoggerFactory loggers,
        IMidiTransport? transport = null, DawDetector? detector = null)
    {
        _opt = options.Value;
        _log = log;
        _transport = transport ?? (_opt.Transport == DawTransportKind.Virtual || _opt.Simulator
            ? new VirtualTransport()
            : new DryWetMidiTransport(Options.Create(new SurfaceOptions { InputPortName = _opt.FromDawPort, OutputPortName = _opt.ToDawPort }),
                loggers.CreateLogger<DryWetMidiTransport>()));
        _detector = detector ?? new DawDetector(_opt.KnownDaws);
        _transport.MessageReceived += OnMessage;
        _transport.ConnectionChanged += OnPortsChanged;
    }

    public string Id => AdapterId;
    public bool IsConnected => _linkActive;
    public TargetCatalog Catalog => TargetCatalog.Empty;
    public IMidiTransport Transport => _transport;

    public string DisplayName => _linkActive
        ? $"DAW: {ActiveDaw ?? "connected"} (Mackie Control)"
        : _detected.Count > 0 ? $"DAW: {string.Join(", ", _detected)} running, not linked" : "DAW: waiting";

    private string? ActiveDaw => _detected.Count > 0 ? string.Join(", ", _detected) : _opt.Simulator ? "Simulated DAW" : null;

    /// <summary>Raised when the link, the ports or the detected DAWs change.</summary>
    public event Action? StateChanged;

    public DawStatus Status()
    {
        bool open = _transport.IsConnected;
        string? portError = open ? null : (_transport as DryWetMidiTransport)?.LastError;
        string? hint = (_opt.Enabled, open, _linkActive, _detected.Count) switch
        {
            (false, _, _, _) => "DAW support is switched off (Targets:Daw:Enabled).",
            (_, false, _, _) => $"Create two virtual MIDI ports named '{_opt.ToDawPort}' and '{_opt.FromDawPort}' (loopMIDI or Windows MIDI Settings on Windows; created automatically on macOS).",
            (_, true, false, > 0) => $"{string.Join(", ", _detected)} is running but has not sent anything yet. In its control surface settings add a Mackie Control device with MIDI input '{_opt.ToDawPort}' and MIDI output '{_opt.FromDawPort}'.",
            (_, true, false, 0) => $"Waiting for a DAW. Set your DAW's Mackie Control device to MIDI input '{_opt.ToDawPort}' and output '{_opt.FromDawPort}'.",
            _ => null,
        };
        DateTime last;
        lock (_gate) last = _lastRx;
        return new DawStatus(_opt.Enabled, _opt.Simulator ? "Simulator" : _opt.Transport.ToString(), _opt.ToDawPort, _opt.FromDawPort,
            open, portError, _linkActive, last == DateTime.MinValue ? null : new DateTimeOffset(last, TimeSpan.Zero), _handshake,
            _detected, _linkActive ? ActiveDaw : null, hint);
    }

    public async Task RunAsync(Action<TargetEvent> sink, Action<bool> connectionChanged, CancellationToken ct)
    {
        if (!_opt.Enabled) return;
        _sink = sink;
        _connectionChanged = connectionChanged;
        connectionChanged(false);
        CreateVirtualPortsIfPossible();

        DawSimulator? simulator = _opt.Simulator && _transport is VirtualTransport vt ? new DawSimulator(vt) : null;
        var connect = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (!_transport.IsConnected) await _transport.ConnectAsync(ct);
                    await Task.Delay(2000, ct);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { _log.LogDebug(ex, "DAW ports not available"); await Task.Delay(2000, CancellationToken.None); }
            }
        }, ct);
        simulator?.Start();

        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            int tick = 0;
            while (await timer.WaitForNextTickAsync(ct))
            {
                DecayMeters();
                if (++tick % 20 == 0) EvaluateLink(); // every 2 s
            }
        }
        catch (OperationCanceledException) { }
        await connect.ContinueWith(_ => { }, TaskScheduler.Default);
        simulator?.Dispose();
        _sink = null;
    }

    public void Send(TargetCommand command)
    {
        switch (command)
        {
            case ForwardSurfaceEvent f when McuHostCodec.EncodeForHost(f.Event) is { } bytes:
                _transport.Send(bytes);
                break;
            case RequestSurfaceImage:
                foreach (var e in Image()) _sink?.Invoke(e);
                break;
        }
    }

    public void SyncAll() => Send(new RequestSurfaceImage());

    // =====================================================================

    private void OnMessage(ReadOnlyMemory<byte> raw)
    {
        var (feedback, reply) = McuHostCodec.DecodeFromHost(raw.Span);
        if (reply is not null)
        {
            _transport.Send(reply);
            if (reply[5] == McuHostCodec.HostConnectionConfirmation || reply[5] == McuHostCodec.HostConnectionQueryReply) _handshake = true;
        }

        bool becameActive;
        lock (_gate)
        {
            _lastRx = DateTime.UtcNow;
            becameActive = !_linkActive;
            _linkActive = true;
            foreach (var f in feedback) Remember(f);
        }
        if (becameActive)
        {
            _detected = _detector.Detect();
            if (_detected.Count > 0) _sawDawProcess = true;
            _log.LogInformation("DAW connected via '{From}': {Daw}", _opt.FromDawPort, ActiveDaw ?? "unknown DAW");
            _connectionChanged?.Invoke(true);
            StateChanged?.Invoke();
        }
        foreach (var f in feedback) _sink?.Invoke(f);
    }

    private void Remember(SurfaceFeedback f)
    {
        switch (f)
        {
            case FaderFeedback x: _faders[x.Strip] = x.Value; break;
            case LedFeedback x: _leds[x.Note] = x.State; break;
            case RingFeedback x: _rings[x.Strip] = x.Ring; break;
            case MeterFeedback x: _meters[x.Strip] = x.Level; _meterUpdated[x.Strip] = DateTime.UtcNow; break;
            case LcdFeedback x:
                for (int i = 0; i < x.Text.Length && x.Offset + i < _lcd.Length; i++) _lcd[x.Offset + i] = x.Text[i];
                break;
            case LcdColorFeedback x: _colors = [.. x.Colors]; break;
            case DisplayFeedback x: _display[x.Index] = x.Character; _dots[x.Index] = x.Dot; break;
        }
    }

    private List<SurfaceFeedback> Image()
    {
        lock (_gate)
        {
            var list = new List<SurfaceFeedback>();
            for (int i = 0; i < _faders.Length; i++) list.Add(new FaderFeedback(i, _faders[i]));
            for (int n = 0; n < _leds.Length; n++)
                if (n is < FaderTouchBase or > FaderTouchBase + MasterFader) list.Add(new LedFeedback(n, _leds[n]));
            for (int s = 0; s < Strips; s++) list.Add(new RingFeedback(s, _rings[s]));
            list.Add(new LcdFeedback(0, new string(_lcd)));
            if (_colors is not null) list.Add(new LcdColorFeedback(_colors));
            for (int i = 0; i < SevenSegDigits; i++) list.Add(new DisplayFeedback(i, _display[i], _dots[i]));
            for (int s = 0; s < Strips; s++) list.Add(new MeterFeedback(s, _meters[s]));
            return list;
        }
    }

    /// <summary>A real MCU lets meters fall when the DAW stops updating them; do the same.</summary>
    private void DecayMeters()
    {
        var now = DateTime.UtcNow;
        List<SurfaceFeedback>? changes = null;
        lock (_gate)
        {
            for (int s = 0; s < Strips; s++)
            {
                if (_meters[s] > 0 && now - _meterUpdated[s] > MeterHold)
                {
                    _meters[s]--;
                    _meterUpdated[s] = now - MeterHold + TimeSpan.FromMilliseconds(100);
                    (changes ??= []).Add(new MeterFeedback(s, _meters[s]));
                }
            }
        }
        if (changes is not null) foreach (var c in changes) _sink?.Invoke(c);
    }

    private void EvaluateLink()
    {
        var detected = _detector.Detect();
        if (_opt.Simulator) detected = [.. detected, "Simulated DAW"];
        bool changed = !detected.SequenceEqual(_detected);
        _detected = detected;
        if (_linkActive && detected.Count > 0) _sawDawProcess = true;

        if (_linkActive)
        {
            DateTime last;
            lock (_gate) last = _lastRx;
            if (_sawDawProcess && detected.Count == 0) Deactivate("the DAW was closed");
            else if (!_sawDawProcess && DateTime.UtcNow - last > _opt.IdleTimeout) Deactivate($"no MIDI from the DAW for {_opt.IdleTimeout.TotalMinutes:0} minutes");
            else if (changed) { _connectionChanged?.Invoke(true); StateChanged?.Invoke(); }
        }
        else if (changed)
        {
            _connectionChanged?.Invoke(false);
            StateChanged?.Invoke();
        }
    }

    private void Deactivate(string reason)
    {
        _linkActive = false;
        _handshake = false;
        _sawDawProcess = false;
        _log.LogInformation("DAW link ended: {Reason}", reason);
        _connectionChanged?.Invoke(false);
        StateChanged?.Invoke();
    }

    private void OnPortsChanged(bool open)
    {
        if (open) _log.LogInformation("DAW ports open: to DAW '{To}', from DAW '{From}'", _opt.ToDawPort, _opt.FromDawPort);
        if (!open && _linkActive) Deactivate("the virtual MIDI ports disappeared");
        else StateChanged?.Invoke();
    }

    private void CreateVirtualPortsIfPossible()
    {
        if (!_opt.CreateVirtualPorts || _transport is not DryWetMidiTransport || !OperatingSystem.IsMacOS()) return;
        foreach (var name in new[] { _opt.ToDawPort, _opt.FromDawPort })
        {
            try
            {
                _virtualPorts.Add(VirtualDevice.Create(name));
                _log.LogInformation("Created virtual MIDI port '{Name}'", name);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not create virtual MIDI port '{Name}'", name);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _transport.DisposeAsync();
        foreach (var v in _virtualPorts) v.Dispose();
    }
}
