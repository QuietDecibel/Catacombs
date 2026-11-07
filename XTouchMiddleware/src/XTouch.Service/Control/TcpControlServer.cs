using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Options;

namespace XTouch.Service.Control;

/// <summary>Line-based text protocol over TCP (default port 9100) for Crestron / AMX / Extron-style controllers.</summary>
public sealed class TcpControlServer(
    IOptions<ControlOptions> options, ControlActions actions, ControlState state, ILogger<TcpControlServer> log) : BackgroundService
{
    private const int MaxLineLength = 4096;
    private int _clients;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Since, DateTime LastSeen)> _sessions = new();

    /// <summary>Connected clients.</summary>
    public IReadOnlyList<(string Address, DateTime Since, DateTime LastSeen)> Clients() =>
        _sessions.Select(kv => (kv.Key, kv.Value.Since, kv.Value.LastSeen)).ToList();

    /// <summary>The port actually listened on (useful when configured as 0).</summary>
    public int Port { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var opt = options.Value.Tcp;
        if (!opt.Enabled) return;

        var listener = new TcpListener(IPAddress.Parse(opt.Bind), opt.Port);
        try
        {
            listener.Start();
        }
        catch (SocketException ex)
        {
            log.LogError(ex, "TCP control server could not listen on {Bind}:{Port}", opt.Bind, opt.Port);
            return;
        }
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        log.LogInformation("TCP control server listening on {Bind}:{Port}", opt.Bind, Port);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
                if (!IpAllowList.Allows(opt.AllowedClients, remote.Address))
                {
                    log.LogWarning("TCP control: rejected {Remote} (not in AllowedClients)", remote);
                    client.Dispose();
                    continue;
                }
                if (Interlocked.Increment(ref _clients) > opt.MaxClients)
                {
                    Interlocked.Decrement(ref _clients);
                    log.LogWarning("TCP control: rejected {Remote} (MaxClients reached)", remote);
                    client.Dispose();
                    continue;
                }
                _ = Task.Run(() => ServeAsync(client, remote, opt.Token, ct), ct);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            listener.Stop();
        }
    }

    private async Task ServeAsync(TcpClient client, IPEndPoint remote, string? token, CancellationToken ct)
    {
        log.LogInformation("TCP control client connected: {Remote}", remote);
        var key = remote.ToString();
        _sessions[key] = (DateTime.UtcNow, DateTime.UtcNow);
        var session = new TextProtocolSession(actions, state, token);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var writeLock = new SemaphoreSlim(1, 1);
        try
        {
            using (client)
            await using (var stream = client.GetStream())
            {
                client.NoDelay = true;
                var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = false };
                async Task WriteLines(IEnumerable<string> lines)
                {
                    await writeLock.WaitAsync(linked.Token);
                    try
                    {
                        foreach (var l in lines) await writer.WriteLineAsync(l);
                        await writer.FlushAsync(linked.Token);
                    }
                    finally { writeLock.Release(); }
                }

                await WriteLines(["XTOUCH-MIDDLEWARE 1 READY" + (token is null ? "" : " AUTH-REQUIRED")]);

                var feedback = Task.Run(async () =>
                {
                    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
                    while (await timer.WaitForNextTickAsync(linked.Token))
                    {
                        var lines = session.PollFeedback();
                        if (lines.Count > 0) await WriteLines(lines);
                    }
                }, linked.Token);

                var reader = new StreamReader(stream, Encoding.UTF8);
                while (!linked.IsCancellationRequested && !session.Closed)
                {
                    var line = await ReadLineAsync(reader, linked.Token);
                    if (line is null) break;
                    _sessions[key] = (_sessions.TryGetValue(key, out var info) ? info.Since : DateTime.UtcNow, DateTime.UtcNow);
                    await WriteLines(session.Execute(line));
                }
                linked.Cancel();
                try { await feedback; } catch (OperationCanceledException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // client went away
        }
        finally
        {
            Interlocked.Decrement(ref _clients);
            _sessions.TryRemove(key, out _);
            log.LogInformation("TCP control client disconnected: {Remote}", remote);
        }
    }

    /// <summary>Reads one line (LF or CRLF), refusing absurdly long lines.</summary>
    private static async Task<string?> ReadLineAsync(StreamReader reader, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buf = new char[1];
        while (true)
        {
            int n = await reader.ReadAsync(buf.AsMemory(), ct);
            if (n == 0) return sb.Length > 0 ? sb.ToString() : null;
            char c = buf[0];
            if (c == '\n') return sb.ToString().TrimEnd('\r');
            if (sb.Length >= MaxLineLength) throw new IOException("Line too long");
            sb.Append(c);
        }
    }
}

public static class IpAllowList
{
    public static bool Allows(IReadOnlyCollection<string> allowed, IPAddress address)
    {
        if (allowed.Count == 0) return true;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return allowed.Any(a => IPAddress.TryParse(a, out var ip) && ip.Equals(address));
    }
}
