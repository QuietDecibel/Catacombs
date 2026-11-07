using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using XTouch.Abstractions;
using XTouch.Abstractions.Targets;
using XTouch.Core.Engine;
using XTouch.Core.Feedback;
using XTouch.Targets.X32;

namespace XTouch.Service.Control;

/// <summary>
/// OSC over UDP (default port 9000) for TouchOSC, Lemur, QLab, Q-SYS, Companion, ... Any client that sends a
/// message is registered for feedback. Address space under /xtouch, see docs/xtouch-middleware/13-ip-control.md.
/// </summary>
public sealed class OscControlServer(
    IOptions<ControlOptions> options, ControlActions actions, ControlState state, ILogger<OscControlServer> log) : BackgroundService
{
    public const string Prefix = "/xtouch";

    private sealed class Client
    {
        public required IPEndPoint ReplyTo { get; init; }
        public DateTime LastSeen;
        public SurfaceSnapshot? LastSurface;
        public int LastBank = -1;
        public string? LastLayer;
        public bool Params;
        public long ParamSeq;
        public bool Static;
        public DateTime Since = DateTime.UtcNow;
    }

    /// <summary>Clients currently receiving feedback.</summary>
    public IReadOnlyList<(string Address, DateTime Since, DateTime LastSeen)> Clients() =>
        _clients.Values.Select(c => (c.ReplyTo.ToString(), c.Since, c.Static ? DateTime.UtcNow : c.LastSeen)).ToList();

    private readonly ConcurrentDictionary<string, Client> _clients = new();
    private UdpClient? _udp;

    public int Port { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var opt = options.Value.Osc;
        if (!opt.Enabled) return;
        try
        {
            _udp = new UdpClient(new IPEndPoint(IPAddress.Parse(opt.Bind), opt.Port));
        }
        catch (SocketException ex)
        {
            log.LogError(ex, "OSC control server could not listen on {Bind}:{Port}", opt.Bind, opt.Port);
            return;
        }
        Port = ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        log.LogInformation("OSC control server listening on udp {Bind}:{Port}", opt.Bind, Port);

        foreach (var target in opt.FeedbackTargets)
        {
            if (TryParseEndpoint(target, out var ep)) _clients[ep.ToString()] = new Client { ReplyTo = ep, LastSeen = DateTime.MaxValue, Static = true };
            else log.LogWarning("OSC: ignoring invalid FeedbackTargets entry '{Target}' (use host:port)", target);
        }

        using var udp = _udp;
        var feedback = FeedbackLoop(udp, opt, ct);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult r;
                try { r = await udp.ReceiveAsync(ct); }
                catch (SocketException) { continue; } // ICMP unreachable from a vanished client
                if (!IpAllowList.Allows(opt.AllowedClients, r.RemoteEndPoint.Address)) continue;
                if (!Osc.TryParse(r.Buffer, out var address, out var args)) continue;

                var reply = opt.ReplyPort > 0 ? new IPEndPoint(r.RemoteEndPoint.Address, opt.ReplyPort) : r.RemoteEndPoint;
                var client = _clients.GetOrAdd(reply.ToString(), _ =>
                {
                    log.LogInformation("OSC client registered: {Client}", reply);
                    return new Client { ReplyTo = reply };
                });
                if (!client.Static) client.LastSeen = DateTime.UtcNow;

                try
                {
                    var error = Handle(client, address, args);
                    if (error is not null)
                    {
                        log.LogDebug("OSC {Address} from {Client}: {Error}", address, reply, error);
                        Send(udp, reply, Osc.Message($"{Prefix}/error", $"{address}: {error}"));
                    }
                }
                catch (Exception ex)
                {
                    log.LogWarning(ex, "OSC message {Address} failed", address);
                }
            }
        }
        catch (OperationCanceledException) { }
        await feedback.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    /// <summary>Handles one incoming message. Returns an error text, or null.</summary>
    private string? Handle(Client client, string address, object[] args)
    {
        if (!address.StartsWith(Prefix + "/", StringComparison.OrdinalIgnoreCase)) return "address must start with " + Prefix;
        var path = address[(Prefix.Length + 1)..];
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "empty address";

        object? arg = args.Length > 0 ? args[0] : null;
        double? number = arg switch { float f => f, int i => i, double d => d, string s when ControlActions.TryParseNumber(s, out var v) => v, _ => null };

        switch (parts[0].ToLowerInvariant())
        {
            case "ping":
                Send(_udp!, client.ReplyTo, Osc.Message($"{Prefix}/pong"));
                return null;
            case "refresh" or "subscribe":
                client.LastSurface = null;
                client.LastBank = -1;
                client.LastLayer = null;
                if (parts.Length > 1 && parts[1].Equals("params", StringComparison.OrdinalIgnoreCase))
                {
                    client.Params = number is null || number >= 0.5;
                    client.ParamSeq = 0;
                }
                return null;
            case "strip" when parts.Length >= 3 && int.TryParse(parts[1], out var strip):
                return HandleStrip(strip, parts[2..], arg, number);
            case "master" when parts.Length >= 2 && parts[1].Equals("fader", StringComparison.OrdinalIgnoreCase):
                return number is { } m ? actions.Master(m) : "expected a number 0..1";
            case "button" when parts.Length >= 2:
            {
                // 1 = press, 0 = release; no argument = press and release
                var action = number is null ? ButtonAction.Press : number >= 0.5 ? ButtonAction.Down : ButtonAction.Up;
                return actions.Button(parts[1], action);
            }
            case "bank":
                if (parts.Length >= 2)
                    return parts[1].ToLowerInvariant() switch
                    {
                        "next" => IfPressed(number, () => actions.ShiftBank(8)),
                        "prev" => IfPressed(number, () => actions.ShiftBank(-8)),
                        _ => "use /bank <offset>, /bank/next or /bank/prev",
                    };
                return number is { } b ? actions.Bank((int)b) : "expected a bank offset";
            case "channel" when parts.Length >= 2:
                return parts[1].ToLowerInvariant() switch
                {
                    "next" => IfPressed(number, () => actions.ShiftBank(1)),
                    "prev" => IfPressed(number, () => actions.ShiftBank(-1)),
                    _ => "use /channel/next or /channel/prev",
                };
            case "layer":
                if (parts.Length >= 2) return IfPressed(number, () => actions.Layer(parts[1]));
                return arg is string layer ? actions.Layer(layer) : "expected a layer id";
            case "param" when parts.Length >= 2:
            {
                var target = string.Join('/', parts[1..]);
                if (arg is null) return null; // query: the value is sent with the next feedback tick for param subscribers
                ParameterValue value = arg is string text && number is null ? ParameterValue.OfText(text) : new ParameterValue(number ?? 0);
                return actions.SetParameter(target, value);
            }
            case "selftest":
                actions.SelfTest();
                return null;
            default:
                return "unknown address";
        }
    }

    private string? HandleStrip(int strip, string[] rest, object? arg, double? number)
    {
        switch (rest[0].ToLowerInvariant())
        {
            case "fader": return number is { } f ? actions.Fader(strip, f) : "expected a number 0..1";
            case "encoder":
                if (rest.Length > 1 && rest[1].Equals("delta", StringComparison.OrdinalIgnoreCase))
                    return number is { } d ? actions.EncoderDelta(strip, (int)Math.Round(d)) : "expected a step count";
                if (rest.Length > 1 && rest[1].Equals("push", StringComparison.OrdinalIgnoreCase))
                    return IfPressed(number, () => actions.EncoderPush(strip));
                return number is { } e ? actions.EncoderValue(strip, e) : "expected a number 0..1";
            case "mute": return actions.StripButton(strip, StripButton.Mute, Switch(arg, number));
            case "solo": return actions.StripButton(strip, StripButton.Solo, Switch(arg, number));
            case "rec": return actions.StripButton(strip, StripButton.Rec, Switch(arg, number));
            case "select": return actions.StripButton(strip, StripButton.Select, Switch(arg, number));
            default: return "unknown strip control";
        }
    }

    // Momentary buttons on tablets send 1 on press and 0 on release; act on press only.
    private static string? IfPressed(double? number, Func<string?> action) => number is null or >= 0.5 ? action() : null;

    private static bool? Switch(object? arg, double? number) =>
        arg is string s && ControlActions.TryParseSwitch(s, out var on) ? on : number is { } n ? n >= 0.5 : null;

    private async Task FeedbackLoop(UdpClient udp, OscControlOptions opt, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(33));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var surface = state.Surface;
                var status = state.Status;
                var now = DateTime.UtcNow;
                foreach (var (key, c) in _clients)
                {
                    if (!c.Static && now - c.LastSeen > opt.ClientTimeout) { _clients.TryRemove(key, out _); continue; }
                    if (!ReferenceEquals(surface, c.LastSurface))
                    {
                        foreach (var item in SurfaceDiff.Compute(c.LastSurface, surface))
                        {
                            if (item.Kind == FeedbackKind.Meter && !opt.SendMeters) continue;
                            var (address, a) = FeedbackFormat.ToOsc(item, Prefix);
                            Send(udp, c.ReplyTo, Osc.Message(address, a));
                        }
                        c.LastSurface = surface;
                    }
                    if (status.BankOffset != c.LastBank) { c.LastBank = status.BankOffset; Send(udp, c.ReplyTo, Osc.Message($"{Prefix}/bank", status.BankOffset)); }
                    if (status.Layer != c.LastLayer) { c.LastLayer = status.Layer; Send(udp, c.ReplyTo, Osc.Message($"{Prefix}/layer", status.Layer)); }
                    if (c.Params)
                    {
                        foreach (var (k, v) in state.ChangedSince(c.ParamSeq, out c.ParamSeq))
                            Send(udp, c.ReplyTo, Osc.Message($"{Prefix}/param/{k}", v.Text is not null ? v.Text : (object)(float)v.Number));
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Send(UdpClient udp, IPEndPoint to, byte[] packet)
    {
        try { udp.Send(packet, packet.Length, to); }
        catch (SocketException ex) { log.LogDebug(ex, "OSC send to {Client} failed", to); }
        catch (ObjectDisposedException) { }
    }

    private static bool TryParseEndpoint(string text, out IPEndPoint endpoint)
    {
        endpoint = null!;
        int colon = text.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(text[(colon + 1)..], out var port)) return false;
        var host = text[..colon];
        var ip = IPAddress.TryParse(host, out var parsed) ? parsed : Dns.GetHostAddresses(host).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
        if (ip is null) return false;
        endpoint = new IPEndPoint(ip, port);
        return true;
    }
}
