using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using XTouch.Abstractions;
using XTouch.Abstractions.Targets;
using XTouch.Surface.Mcu;
using XTouch.Surface.Transport;
using XTouch.Targets.Daw.Platform;
using XTouch.Targets.Daw.Ump;

namespace XTouch.Targets.Daw.Tests;

public class UmpCodecTests
{
    private static byte[] RoundTrip(params byte[] midi1)
    {
        var back = new UmpToMidi1();
        byte[]? result = null;
        foreach (var packet in UmpCodec.FromMidi1(midi1)) result = back.Convert(packet) ?? result;
        return result!;
    }

    [Fact]
    public void Channel_voice_is_one_type_2_word()
    {
        var p = Assert.Single(UmpCodec.FromMidi1([0x90, 0x5E, 0x7F]));
        Assert.Equal(0x20905E7Fu, Assert.Single(p));
        Assert.Equal(0x21E27F7Fu, UmpCodec.FromMidi1([0xE2, 0x7F, 0x7F], group: 1)[0][0]);
        Assert.Equal(0x20D05C00u, UmpCodec.FromMidi1([0xD0, 0x5C])[0][0]); // two-byte message
    }

    [Theory]
    [InlineData(new byte[] { 0x90, 0x10, 0x7F })]
    [InlineData(new byte[] { 0x80, 0x10, 0x40 })]
    [InlineData(new byte[] { 0xB0, 0x30, 0x46 })]
    [InlineData(new byte[] { 0xE8, 0x12, 0x34 })]
    [InlineData(new byte[] { 0xD0, 0x5C })]
    public void Channel_voice_round_trips(byte[] message) => Assert.Equal(message, RoundTrip(message));

    [Fact]
    public void Sysex_is_split_into_six_byte_packets_and_reassembled()
    {
        var lcd = McuEncoder.LcdText(0, new string('A', 56)); // F0 00 00 66 14 12 00 + 56 chars + F7 = 62 data bytes
        var packets = UmpCodec.FromMidi1(lcd);
        Assert.Equal(11, packets.Count);
        Assert.All(packets, p => Assert.Equal(2, p.Length));
        Assert.Equal(1u, (packets[0][0] >> 20) & 0xF);  // start
        Assert.Equal(2u, (packets[1][0] >> 20) & 0xF);  // continue
        Assert.Equal(3u, (packets[^1][0] >> 20) & 0xF); // end
        Assert.Equal(lcd, RoundTrip(lcd));

        byte[] query = [0xF0, 0x00, 0x00, 0x66, 0x14, 0x00, 0xF7];
        var single = Assert.Single(UmpCodec.FromMidi1(query));
        Assert.Equal(0u, (single[0] >> 20) & 0xF);      // complete in one packet
        Assert.Equal(query, RoundTrip(query));
    }

    [Fact]
    public void Midi2_channel_voice_from_an_sdk_daw_is_understood()
    {
        var c = new UmpToMidi1();
        // Note on, channel 1, note 0x10, velocity 0xFFFF → velocity 127
        Assert.Equal([0x90, 0x10, 0x7F], c.Convert([0x40901000u, 0xFFFF0000u]));
        // Note on with a tiny velocity must stay a note-on
        Assert.Equal([0x90, 0x10, 0x01], c.Convert([0x40901000u, 0x00010000u]));
        // CC 0x30, full scale
        Assert.Equal([0xB0, 0x30, 0x7F], c.Convert([0x40B03000u, 0xFFFFFFFFu]));
        // Pitch bend, channel 3, 32-bit centre → 14-bit centre (0x2000)
        Assert.Equal([0xE2, 0x00, 0x40], c.Convert([0x40E20000u, 0x80000000u]));
        // Per-note controller: not used by Mackie Control → ignored
        Assert.Null(c.Convert([0x40000000u, 0u]));
    }

    [Fact]
    public void Sysex_continue_without_start_is_ignored()
    {
        Assert.Null(new UmpToMidi1().Convert([0x30260001u, 0x02030405u]));
    }
}

public class DeviceTransportTests
{
    /// <summary>A transport like the Windows MIDI Services device: knows when the DAW opens it.</summary>
    private sealed class FakeDevice : IMidiTransport, IPeerAwareTransport, ITransportDiagnostics
    {
        public VirtualTransport Wire { get; } = new();
        public string Name => "X-Touch Middleware";
        public bool IsConnected => Wire.IsConnected;
        public bool PeerConnected { get; private set; }
        public string? LastError => null;
        public event Action<ReadOnlyMemory<byte>>? MessageReceived { add => Wire.MessageReceived += value; remove => Wire.MessageReceived -= value; }
        public event Action<bool>? ConnectionChanged { add => Wire.ConnectionChanged += value; remove => Wire.ConnectionChanged -= value; }
        public event Action<bool>? PeerChanged;
        public Task ConnectAsync(CancellationToken ct) => Wire.ConnectAsync(ct);
        public void Send(ReadOnlySpan<byte> message) => Wire.Send(message);
        public void Open(bool open) { PeerConnected = open; PeerChanged?.Invoke(open); }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakePlatform(IMidiTransport device, bool available = true) : IDawPlatformSupport
    {
        public string Name => "fake";
        public List<string> LoopbacksRequested { get; } = [];
        public bool IsAvailable(out string? reason) { reason = available ? null : "not here"; return available; }
        public IMidiTransport CreateVirtualDevice(string deviceName) => device;
        public IDisposable? CreateLoopbackPorts(IReadOnlyList<string> names) { LoopbacksRequested.AddRange(names); return null; }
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

    private static DawOptions DeviceOptions() => new() { Transport = DawTransportKind.WindowsMidiServices };

    [Fact]
    public async Task Opening_the_device_links_the_daw_even_before_it_sends_anything()
    {
        var device = new FakeDevice();
        var processes = new List<string> { "MyDaw" };
        var adapter = new DawAdapter(Options.Create(DeviceOptions()), NullLogger<DawAdapter>.Instance, NullLoggerFactory.Instance,
            detector: new DawDetector(["My DAW=mydaw*"], () => processes), platform: new FakePlatform(device));
        var connections = new ConcurrentQueue<bool>();
        using var cts = new CancellationTokenSource();
        var run = adapter.RunAsync(_ => { }, connections.Enqueue, cts.Token);
        await Until(() => device.IsConnected);

        var status = adapter.Status();
        Assert.Equal("X-Touch Middleware", status.ToDawPort);
        Assert.Equal("WindowsMidiServices", status.Transport);
        Assert.Contains("select the MIDI device 'X-Touch Middleware'", status.Hint);

        device.Open(true);
        Assert.True(adapter.IsConnected);
        Assert.Equal("DAW: My DAW (Mackie Control)", adapter.DisplayName);

        processes.Clear();                 // process no longer recognized, but the device is still open → stay linked
        await Task.Delay(2300);            // one link evaluation
        Assert.True(adapter.IsConnected);
        device.Open(false);                // the DAW closes the device → link ends
        Assert.False(adapter.IsConnected);
        Assert.False(connections.Last());

        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Closing_the_device_ends_the_link()
    {
        var device = new FakeDevice();
        var adapter = new DawAdapter(Options.Create(DeviceOptions()), NullLogger<DawAdapter>.Instance, NullLoggerFactory.Instance,
            detector: new DawDetector(processNames: () => []), platform: new FakePlatform(device));
        using var cts = new CancellationTokenSource();
        var run = adapter.RunAsync(_ => { }, _ => { }, cts.Token);
        await Until(() => device.IsConnected);
        device.Open(true);
        device.Wire.Inject(McuEncoder.LcdText(0, "Track 1"));
        Assert.True(adapter.IsConnected);
        device.Open(false);
        Assert.False(adapter.IsConnected);
        cts.Cancel();
        await run;
    }

    [Fact]
    public void Device_mode_without_the_plugin_explains_what_is_missing()
    {
        var adapter = new DawAdapter(Options.Create(DeviceOptions()), NullLogger<DawAdapter>.Instance, NullLoggerFactory.Instance,
            detector: new DawDetector(processNames: () => []));
        var status = adapter.Status();
        Assert.False(status.PortsOpen);
        Assert.NotNull(status.PortError);
        Assert.Equal(status.PortError, status.Hint);
        Assert.Contains(OperatingSystem.IsWindows() ? "not installed" : "only available on Windows", status.Hint);
    }

    [Fact]
    public void Unavailable_windows_midi_services_is_reported()
    {
        var adapter = new DawAdapter(Options.Create(DeviceOptions()), NullLogger<DawAdapter>.Instance, NullLoggerFactory.Instance,
            detector: new DawDetector(processNames: () => []), platform: new FakePlatform(new FakeDevice(), available: false));
        Assert.Equal("not here", adapter.Status().PortError);
    }

    [Fact]
    public void Plugin_loader_finds_nothing_off_windows_or_without_the_dll()
    {
        Assert.Null(DawPlatform.Load(NullLoggerFactory.Instance, Path.GetTempPath()));
    }
}
