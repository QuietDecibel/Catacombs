using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using XTouch.Abstractions;
using XTouch.Abstractions.Targets;
using XTouch.Surface.Mcu;
using XTouch.Surface.Transport;

namespace XTouch.Targets.Daw.Tests;

public class DawDetectorTests
{
    [Theory]
    [InlineData("reaper", "REAPER")]
    [InlineData("SpeakUp", "SpeakUp")]
    [InlineData("Cubase14", "Cubase")]
    [InlineData("Ableton Live 12 Suite", "Ableton Live")]
    [InlineData("Studio One", "Studio One")]
    [InlineData("Bitwig Studio", "Bitwig Studio")]
    [InlineData("FL64", "FL Studio")]
    [InlineData("Logic Pro X", "Logic Pro")]
    public void Recognizes_daws(string process, string daw) =>
        Assert.Equal([daw], new DawDetector(processNames: () => ["explorer", process]).Detect());

    [Fact]
    public void Ignores_other_programs_and_supports_custom_entries()
    {
        Assert.Empty(new DawDetector(processNames: () => ["chrome", "liveupdate", "reapertool"]).Detect());
        Assert.Equal(["My DAW"], new DawDetector(["My DAW=mydaw*"], () => ["MyDaw2"]).Detect());
    }
}

public class DawAdapterTests
{
    private sealed class Rig : IAsyncDisposable
    {
        public VirtualTransport Wire { get; } = new();
        public List<string> Processes { get; } = [];
        public ConcurrentQueue<TargetEvent> Events { get; } = new();
        public ConcurrentQueue<bool> Connections { get; } = new();
        public DawAdapter Adapter { get; }
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _run;

        public Rig(TimeSpan? idle = null)
        {
            Adapter = new DawAdapter(Options.Create(new DawOptions { Transport = DawTransportKind.Virtual, IdleTimeout = idle ?? TimeSpan.FromMinutes(10) }),
                NullLogger<DawAdapter>.Instance, NullLoggerFactory.Instance, Wire, new DawDetector(processNames: () => Processes.ToList()));
            _run = Adapter.RunAsync(Events.Enqueue, Connections.Enqueue, _cts.Token);
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            await _run;
        }
    }

    private static async Task Until(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException();
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task First_message_from_the_daw_activates_the_link_and_feedback_flows()
    {
        await using var rig = new Rig();
        await Until(() => rig.Wire.IsConnected);
        Assert.False(rig.Adapter.IsConnected);
        Assert.Contains("Waiting", rig.Adapter.Status().Hint);

        rig.Processes.Add("reaper");
        rig.Wire.Inject(McuEncoder.LcdText(0, "Vocals "));
        Assert.True(rig.Adapter.IsConnected);
        Assert.Contains(true, rig.Connections);
        Assert.Contains(new LcdFeedback(0, "Vocals "), rig.Events);
        Assert.Equal("DAW: REAPER (Mackie Control)", rig.Adapter.DisplayName);
        Assert.Null(rig.Adapter.Status().Hint);
    }

    [Fact]
    public async Task Handshake_is_answered_and_surface_input_is_forwarded()
    {
        await using var rig = new Rig();
        await Until(() => rig.Wire.IsConnected);
        rig.Wire.Inject(0xF0, 0x00, 0x00, 0x66, 0x14, 0x00, 0xF7);
        Assert.Contains(rig.Wire.Sent, m => m.Length > 6 && m[5] == 0x01);
        Assert.True(rig.Adapter.Status().Handshake);

        rig.Adapter.Send(new ForwardSurfaceEvent(new ButtonChanged(0x5E, true)));
        Assert.Contains(rig.Wire.Sent, m => m.SequenceEqual(new byte[] { 0x90, 0x5E, 0x7F }));
    }

    [Fact]
    public async Task Image_is_replayed_on_request()
    {
        await using var rig = new Rig();
        await Until(() => rig.Wire.IsConnected);
        rig.Wire.Inject(McuEncoder.Fader(1, 0.5));
        rig.Wire.Inject(McuEncoder.Led(0x10, LedState.On));
        while (rig.Events.TryDequeue(out _)) { }
        rig.Adapter.Send(new RequestSurfaceImage());
        Assert.Contains(new FaderFeedback(1, 0.5), rig.Events.Select(e => e is FaderFeedback f ? f with { Value = Math.Round(f.Value, 3) } : e));
        Assert.Contains(new LedFeedback(0x10, LedState.On), rig.Events);
        Assert.Contains(rig.Events, e => e is LcdFeedback { Offset: 0, Text.Length: 112 });
    }

    [Fact]
    public async Task Meters_decay_when_the_daw_stops_sending()
    {
        await using var rig = new Rig();
        await Until(() => rig.Wire.IsConnected);
        rig.Wire.Inject(McuEncoder.Meter(0, 6));
        await Until(() => rig.Events.OfType<MeterFeedback>().Any(m => m.Strip == 0 && m.Level == 0));
    }

    [Fact]
    public async Task Link_ends_when_the_daw_process_exits()
    {
        await using var rig = new Rig();
        await Until(() => rig.Wire.IsConnected);
        rig.Processes.Add("Cubase14");
        rig.Wire.Inject(McuEncoder.Led(0x5E, LedState.On));
        Assert.True(rig.Adapter.IsConnected);
        rig.Processes.Clear();
        await Until(() => !rig.Adapter.IsConnected, 6000);
        Assert.False(rig.Connections.Last());
    }

    [Fact]
    public async Task Unrecognized_daws_time_out_after_silence()
    {
        await using var rig = new Rig(idle: TimeSpan.FromMilliseconds(500));
        await Until(() => rig.Wire.IsConnected);
        rig.Wire.Inject(McuEncoder.Led(0x5E, LedState.On));
        Assert.True(rig.Adapter.IsConnected);
        await Until(() => !rig.Adapter.IsConnected, 6000);
    }

    [Fact]
    public async Task Simulator_behaves_like_a_daw()
    {
        var wire = new VirtualTransport();
        await wire.ConnectAsync(CancellationToken.None);
        var events = new ConcurrentQueue<byte[]>();
        wire.MessageReceived += m => events.Enqueue(m.ToArray());
        using var sim = new DawSimulator(wire);
        sim.Start();
        await Until(() => events.Any(m => m[0] == 0xF0 && m.Length > 7 && m[5] == 0x12));
        wire.Send([0x90, 0x10, 0x7F]); // press MUTE 1 "on the surface"
        await Until(() => events.Any(m => m.SequenceEqual(new byte[] { 0x90, 0x10, 0x7F })));
    }
}
