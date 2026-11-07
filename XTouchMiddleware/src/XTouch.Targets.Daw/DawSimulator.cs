using System.Text;
using XTouch.Abstractions.Mcu;
using XTouch.Surface.Mcu;
using XTouch.Surface.Transport;
using static XTouch.Abstractions.Mcu.McuConstants;

namespace XTouch.Targets.Daw;

/// <summary>
/// A tiny Mackie Control host standing in for a DAW: 24 tracks with names, faders, pan, mute/solo/rec/select,
/// banking, transport and a running timecode with meters while playing. For demos and tests.
/// </summary>
public sealed class DawSimulator : IDisposable
{
    private const int Tracks = 24;
    private readonly VirtualTransport _wire;
    private readonly double[] _fader = Enumerable.Repeat(0.7, Tracks).ToArray();
    private readonly int[] _pan = Enumerable.Repeat(6, Tracks).ToArray();
    private readonly bool[] _mute = new bool[Tracks], _solo = new bool[Tracks], _rec = new bool[Tracks];
    private double _master = 0.75;
    private int _bank, _selected = -1;
    private bool _playing;
    private double _seconds;
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _gate = new();

    public DawSimulator(VirtualTransport wire)
    {
        _wire = wire;
        // The adapter "sends to the DAW" by Send(); the simulator hears those messages.
        _wire.MessageSent += OnFromSurface;
    }

    public void Start()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(300);
            Host([0xF0, 0x00, 0x00, 0x66, 0x14, 0x00, 0xF7]); // device query, like Logic
            RepaintAll();
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
            try
            {
                while (await timer.WaitForNextTickAsync(_cts.Token)) Tick();
            }
            catch (OperationCanceledException) { }
        });
    }

    private void Host(byte[] m) => _wire.Inject(m);

    private void OnFromSurface(byte[] m)
    {
        if (m.Length < 3 || m[0] == 0xF0) return; // handshake replies
        lock (_gate)
        {
            int status = m[0] & 0xF0;
            if (status == 0xE0)
            {
                int strip = m[0] & 0x0F;
                double v = ((m[2] << 7) | m[1]) / 16383.0;
                if (strip == MasterFader) _master = v;
                else if (Track(strip) is { } t) { _fader[t] = v; Host(McuEncoder.Fader(strip, v)); PaintStrip(strip); }
                return;
            }
            if (status == 0xB0 && m[1] is >= VPotBase and < VPotBase + Strips && Track(m[1] - VPotBase) is { } pt)
            {
                int delta = (m[2] & 0x40) != 0 ? -(m[2] & 0x3F) : m[2] & 0x3F;
                _pan[pt] = Math.Clamp(_pan[pt] + Math.Sign(delta), 1, 11);
                PaintStrip(m[1] - VPotBase);
                return;
            }
            if (status != 0x90 || m[2] == 0) return; // react on press
            int note = m[1];
            switch (note)
            {
                case < SoloBase when Track(note) is { } r: _rec[r] = !_rec[r]; PaintStrip(note); break;
                case < MuteBase when Track(note - SoloBase) is { } s: _solo[s] = !_solo[s]; PaintStrip(note - SoloBase); break;
                case < SelectBase when Track(note - MuteBase) is { } mu: _mute[mu] = !_mute[mu]; PaintStrip(note - MuteBase); break;
                case < VPotPushBase when Track(note - SelectBase) is { } se: _selected = _selected == se ? -1 : se; RepaintAll(); break;
                case < AssignTrack when Track(note - VPotPushBase) is { } pp: _pan[pp] = 6; PaintStrip(note - VPotPushBase); break;
                case BankLeft: _bank = Math.Max(0, _bank - Strips); RepaintAll(); break;
                case BankRight: _bank = Math.Min(Tracks - Strips, _bank + Strips); RepaintAll(); break;
                case ChannelLeft: _bank = Math.Max(0, _bank - 1); RepaintAll(); break;
                case ChannelRight: _bank = Math.Min(Tracks - Strips, _bank + 1); RepaintAll(); break;
                case Play: _playing = true; PaintTransport(); break;
                case Stop: _playing = false; PaintTransport(); break;
                case Rewind: _seconds = 0; break;
            }
        }
    }

    private int? Track(int strip) => strip is >= 0 and < Strips && _bank + strip < Tracks ? _bank + strip : null;

    private void RepaintAll()
    {
        lock (_gate)
        {
            var top = new StringBuilder();
            for (int s = 0; s < Strips; s++) top.Append(SurfaceText.Center($"Trk {_bank + s + 1}"));
            Host(McuEncoder.LcdText(0, top.ToString()));
            for (int s = 0; s < Strips; s++) PaintStrip(s);
            Host(McuEncoder.Fader(MasterFader, _master));
            Host(McuEncoder.Led(AssignPan, Abstractions.LedState.On));
            var assign = $"{_bank / Strips + 1,2}";
            Host(McuEncoder.SevenSegment(0, assign[0]));
            Host(McuEncoder.SevenSegment(1, assign[1]));
            PaintTransport();
        }
    }

    private void PaintStrip(int s)
    {
        if (Track(s) is not { } t) return;
        Host(McuEncoder.Fader(s, _fader[t]));
        Host(McuEncoder.Ring(s, new Abstractions.RingState(Abstractions.RingMode.BoostCut, _pan[t], _pan[t] == 6)));
        Host(McuEncoder.Led(RecBase + s, _rec[t] ? Abstractions.LedState.On : Abstractions.LedState.Off));
        Host(McuEncoder.Led(SoloBase + s, _solo[t] ? Abstractions.LedState.On : Abstractions.LedState.Off));
        Host(McuEncoder.Led(MuteBase + s, _mute[t] ? Abstractions.LedState.On : Abstractions.LedState.Off));
        Host(McuEncoder.Led(SelectBase + s, _selected == t ? Abstractions.LedState.On : Abstractions.LedState.Off));
        int pan = (_pan[t] - 6) * 20;
        Host(McuEncoder.LcdText(LcdLineLength + s * LcdCellWidth, SurfaceText.Center(pan == 0 ? "C" : pan < 0 ? $"L{-pan}" : $"R{pan}")));
    }

    private void PaintTransport()
    {
        Host(McuEncoder.Led(Play, _playing ? Abstractions.LedState.On : Abstractions.LedState.Off));
        Host(McuEncoder.Led(Stop, _playing ? Abstractions.LedState.Off : Abstractions.LedState.On));
    }

    private void Tick()
    {
        lock (_gate)
        {
            if (!_playing) return;
            _seconds += 0.1;
            // Timecode "HH.MM.SS.FF" on digits 2..11 (10 digits: hh mm ss fff without separators but with dots).
            var ts = TimeSpan.FromSeconds(_seconds);
            var text = $"{ts.Hours:00}{ts.Minutes:00}{ts.Seconds:00}{ts.Milliseconds / 10:00}  ";
            for (int i = 0; i < 10; i++) Host(McuEncoder.SevenSegment(2 + i, text[i], dot: i is 1 or 3 or 5));
            for (int s = 0; s < Strips; s++)
            {
                if (Track(s) is not { } t || _mute[t]) continue;
                int level = (int)Math.Round(_fader[t] * 12 * (0.55 + 0.45 * Math.Sin(_seconds * (2 + t % 5) + t)));
                Host(McuEncoder.Meter(s, Math.Clamp(level, 0, 12)));
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _wire.MessageSent -= OnFromSurface;
    }
}
