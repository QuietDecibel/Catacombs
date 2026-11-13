using Microsoft.Extensions.Logging;
using Windows.Devices.Midi2;
using Windows.Devices.Midi2.Enumeration;
using Windows.Devices.Midi2.Transports.Virtual;
using XTouch.Abstractions;
using XTouch.Targets.Daw.Platform;
using XTouch.Targets.Daw.Ump;

namespace XTouch.Daw.WindowsMidiServices;

/// <summary>
/// A MIDI device hosted by the service through Windows MIDI Services. DAWs see it as "X-Touch Middleware" (UMP
/// endpoint for SDK-based apps, MIDI 1.0 port for older ones) for as long as the service runs. Speaks MIDI 1.0
/// Mackie Control over UMP, and knows when a DAW has the device open.
/// </summary>
public sealed class VirtualDeviceTransport(string deviceName, ILogger<VirtualDeviceTransport> log)
    : IMidiTransport, ITransportDiagnostics, IPeerAwareTransport
{
    private readonly Lock _gate = new();
    private readonly UmpToMidi1 _fromUmp = new();
    private MidiSession? _session;
    private MidiVirtualDevice? _device;
    private MidiEndpointConnection? _connection;
    private volatile bool _peer;

    public string Name => deviceName;
    public bool IsConnected { get { lock (_gate) return _connection is { IsOpen: true }; } }
    public string? LastError { get; private set; }
    public bool PeerConnected => _peer;

    public event Action<ReadOnlyMemory<byte>>? MessageReceived;
    public event Action<bool>? ConnectionChanged;
    public event Action<bool>? PeerChanged;

    public async Task ConnectAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !IsConnected)
        {
            if (TryCreate()) return;
            await Task.Delay(5000, ct);
        }
    }

    private bool TryCreate()
    {
        try
        {
            if (!MidiApi.EnsureServiceAvailable())
            {
                LastError = "Windows MIDI Services is not running on this PC.";
                return false;
            }

            var endpointInfo = new MidiDeclaredEndpointInfo
            {
                Name = deviceName,
                ProductInstanceId = "XTM0001",
                SpecificationVersionMajor = 1,
                SpecificationVersionMinor = 1,
                SupportsMidi10Protocol = true,
                SupportsMidi20Protocol = true,
                SupportsReceivingJitterReductionTimestamps = false,
                SupportsSendingJitterReductionTimestamps = false,
                HasStaticFunctionBlocks = true,
                DeclaredFunctionBlockCount = 1,
            };
            var userInfo = new MidiEndpointUserSuppliedInfo
            {
                Name = deviceName,
                Description = "Behringer X-Touch through X-Touch Middleware (Mackie Control)",
            };
            var config = new MidiVirtualDeviceCreationConfig(
                deviceName, "Behringer X-Touch through X-Touch Middleware (Mackie Control)", "X-Touch Middleware",
                endpointInfo, new MidiDeclaredDeviceIdentity(), userInfo);

            // One bidirectional group that also appears as a MIDI 1.0 port for older applications.
            config.FunctionBlocks.Add(new MidiFunctionBlock
            {
                Number = 0,
                Name = "Mackie Control",
                IsActive = true,
                UIHint = MidiFunctionBlockUIHint.Bidirectional,
                Direction = MidiFunctionBlockDirection.Bidirectional,
                FirstGroup = new MidiGroup(0),
                GroupCount = 1,
                RepresentsMidi10Connection = MidiFunctionBlockRepresentsMidi10Connection.YesBandwidthUnrestricted,
                MaxSystemExclusive8Streams = 0,
                MidiCIMessageVersionFormat = 0,
            });

            var session = MidiSession.Create(deviceName);
            if (session is null) { LastError = "Could not create a Windows MIDI Services session."; return false; }

            var device = MidiVirtualDeviceManager.CreateVirtualDevice(config);
            if (device is null)
            {
                session.Dispose();
                LastError = $"Could not create the '{deviceName}' MIDI device (is another copy of the service running?).";
                return false;
            }
            device.SuppressHandledMessages = true; // endpoint discovery is answered by the device; don't pass it on
            device.ClientEndpointInUseChanged += (_, e) => SetPeer(e.IsClientEndpointInUse);

            var connection = session.CreateEndpointConnection(device.DeviceEndpointDeviceId);
            if (connection is null || connection.AddMessageProcessingPlugin(device) != MidiMessageProcessingPluginAddResult.Succeeded)
            {
                session.Dispose();
                LastError = "Could not attach to the MIDI device.";
                return false;
            }
            connection.MessageReceived += OnMessageReceived;
            if (!connection.Open())
            {
                session.Dispose();
                LastError = "Could not open the MIDI device.";
                return false;
            }

            lock (_gate)
            {
                _session = session;
                _device = device;
                _connection = connection;
            }
            LastError = null;
            log.LogInformation("Created MIDI device '{Device}' with Windows MIDI Services", deviceName);
            ConnectionChanged?.Invoke(true);
            SetPeer(device.IsClientEndpointInUse);
            return true;
        }
        catch (Exception ex)
        {
            LastError = $"Windows MIDI Services error: {ex.Message}";
            log.LogWarning(ex, "Could not create the MIDI device '{Device}'", deviceName);
            return false;
        }
    }

    private void SetPeer(bool inUse)
    {
        if (_peer == inUse) return;
        _peer = inUse;
        log.LogInformation(inUse ? "An application opened '{Device}'" : "The application closed '{Device}'", deviceName);
        PeerChanged?.Invoke(inUse);
    }

    private void OnMessageReceived(IMidiMessageReceivedEventSource sender, MidiMessageReceivedEventArgs args)
    {
        byte count = args.FillWords(out uint w0, out uint w1, out uint w2, out uint w3);
        if (count == 0) return;
        ReadOnlySpan<uint> words = [w0, w1, w2, w3];
        byte[]? midi1;
        lock (_fromUmp) midi1 = _fromUmp.Convert(words[..Math.Min((int)count, 4)]);
        if (midi1 is not null) MessageReceived?.Invoke(midi1);
    }

    public void Send(ReadOnlySpan<byte> message)
    {
        MidiEndpointConnection? connection;
        lock (_gate) connection = _connection;
        if (connection is null) return;
        foreach (var packet in UmpCodec.FromMidi1(message))
        {
            var result = packet.Length == 1
                ? connection.SendSingleMessageWords(0, packet[0])
                : connection.SendSingleMessageWords(0, packet[0], packet[1]);
            if (!MidiEndpointConnection.SendMessageSucceeded(result))
            {
                LastError = $"Sending to '{deviceName}' failed: {result}";
                log.LogDebug("Send failed: {Result}", result);
                return;
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        MidiSession? session;
        MidiEndpointConnection? connection;
        lock (_gate)
        {
            session = _session;
            connection = _connection;
            _session = null;
            _device = null;
            _connection = null;
        }
        try
        {
            if (session is not null && connection is not null) session.DisconnectEndpointConnection(connection.ConnectionId);
            session?.Dispose(); // the device disappears when its owner disconnects
        }
        catch (Exception ex)
        {
            log.LogDebug(ex, "Closing the MIDI device failed");
        }
        return ValueTask.CompletedTask;
    }
}
