using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using XTouch.Contracts;
using XTouch.Service.Control;
using XTouch.Targets.X32;

namespace XTouch.Integration.Tests;

/// <summary>The IP control interfaces (TCP text, OSC, REST, SSE) and IoT devices, against the full service.</summary>
public sealed class IpControlTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "xtouch-ip-" + Guid.NewGuid().ToString("N"));
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Surface:Transport", "Virtual");
            b.UseSetting("Targets:X32:Emulator", "true");
            b.UseSetting("Targets:X32:EmulatorPort", "0");
            b.UseSetting("Targets:Iot:Devices:0:Id", "stage-lights");
            b.UseSetting("Targets:Iot:Devices:0:Driver", "Virtual");
            b.UseSetting("Targets:Iot:Devices:1:Id", "house-lights");
            b.UseSetting("Targets:Iot:Devices:1:Driver", "Virtual");
            b.UseSetting("Control:Osc:Enabled", "true");
            b.UseSetting("Control:Osc:Bind", "127.0.0.1");
            b.UseSetting("Control:Osc:Port", "0");
            b.UseSetting("Control:Tcp:Enabled", "true");
            b.UseSetting("Control:Tcp:Bind", "127.0.0.1");
            b.UseSetting("Control:Tcp:Port", "0");
            b.UseSetting("Profiles:Directory", _dir);
            b.UseSetting("Serilog:WriteTo:1:Args:path", Path.Combine(_dir, "logs", "x-.log"));
        });
        _http = _factory.CreateClient();
        await Until(async () => (await _http.GetFromJsonAsync<SurfaceDto>("/api/surface"))!.Strips.FirstOrDefault()?.Top.Trim() == "Kick");
        await Until(() => Task.FromResult(_factory.Services.GetRequiredService<TcpControlServer>().Port > 0 && _factory.Services.GetRequiredService<OscControlServer>().Port > 0));
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static async Task Until(Func<Task<bool>> condition, int timeoutMs = 8000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!await condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException();
            await Task.Delay(50);
        }
    }

    private X32Emulator Emulator => _factory.Services.GetRequiredService<XTouch.Service.Workers.TargetsWorker>().Emulator!;

    // ----- TCP text protocol -----

    private sealed class TextClient : IAsyncDisposable
    {
        private readonly TcpClient _tcp = new();
        private StreamReader _reader = null!;
        private StreamWriter _writer = null!;

        public async Task<string> ConnectAsync(int port)
        {
            await _tcp.ConnectAsync(IPAddress.Loopback, port);
            var s = _tcp.GetStream();
            _reader = new StreamReader(s, Encoding.UTF8);
            _writer = new StreamWriter(s, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
            return (await ReadLine())!;
        }

        public async Task<string> Send(string line)
        {
            await _writer.WriteLineAsync(line);
            return (await ReadLine())!;
        }

        public async Task<string?> ReadLine()
        {
            using var cts = new CancellationTokenSource(5000);
            return await _reader.ReadLineAsync(cts.Token);
        }

        public async ValueTask DisposeAsync() { _tcp.Dispose(); await Task.CompletedTask; }
    }

    [Fact]
    public async Task Tcp_text_protocol_controls_the_mixer_and_reports_feedback()
    {
        await using var c = new TextClient();
        Assert.StartsWith("XTOUCH-MIDDLEWARE 1 READY", await c.ConnectAsync(_factory.Services.GetRequiredService<TcpControlServer>().Port));
        Assert.Equal("PONG", await c.Send("PING"));
        Assert.Equal("NAME 1 \"Kick\"", await c.Send("GET NAME 1"));
        Assert.Equal("OK", await c.Send("FADER 2 0.25"));
        await Until(() => Task.FromResult(Emulator.Get("ch/02/mix/fader") is float f && Math.Abs(f - 0.25f) < 0.001f));
        Assert.Equal("OK", await c.Send("MUTE 2 ON"));
        await Until(() => Task.FromResult(Emulator.Get("ch/02/mix/on") is int on && on == 0));
        Assert.StartsWith("ERR", await c.Send("FADER 9 0.5"));
        Assert.StartsWith("ERR", await c.Send("WHATEVER"));

        Assert.Equal("OK", await c.Send("SUBSCRIBE"));
        Emulator.SetFromConsole("ch/03/config/name", "Vox");
        string? line;
        do { line = await c.ReadLine(); } while (line is not null && line != "NAME 3 \"Vox\"");
        Assert.Equal("NAME 3 \"Vox\"", line);
    }

    [Fact]
    public async Task Tcp_set_and_get_reach_iot_devices()
    {
        await using var c = new TextClient();
        await c.ConnectAsync(_factory.Services.GetRequiredService<TcpControlServer>().Port);
        Assert.Equal("OK", await c.Send("SET iot:house-lights/power ON"));
        await Until(async () => (await c.Send("GET iot:house-lights/power")) == "PARAM iot:house-lights/power 1");
    }

    // ----- OSC -----

    [Fact]
    public async Task Osc_controls_the_surface_and_sends_feedback_to_the_client()
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var server = new IPEndPoint(IPAddress.Loopback, _factory.Services.GetRequiredService<OscControlServer>().Port);
        await udp.SendAsync(Osc.Message("/xtouch/strip/4/fader", 0.1f), server);
        await udp.SendAsync(Osc.Message("/xtouch/button/F7", 1), server);  // F7 → iot:stage-lights/power (default profile)
        await udp.SendAsync(Osc.Message("/xtouch/button/F7", 0), server);
        await Until(() => Task.FromResult(Emulator.Get("ch/04/mix/fader") is float f && Math.Abs(f - 0.1f) < 0.001f));

        var received = new Dictionary<string, object?>();
        await Until(async () =>
        {
            using var cts = new CancellationTokenSource(300);
            try
            {
                while (true)
                {
                    var r = await udp.ReceiveAsync(cts.Token);
                    if (Osc.TryParse(r.Buffer, out var a, out var args)) received[a] = args.FirstOrDefault();
                }
            }
            catch (OperationCanceledException) { }
            return received.TryGetValue("/xtouch/button/F7", out var lit) && lit is 1
                && received.TryGetValue("/xtouch/strip/1/name", out var n) && n is "Kick";
        });
        Assert.Equal(0.1f, (float)received["/xtouch/strip/4/fader"]!, 3);
    }

    // ----- REST + SSE -----

    [Fact]
    public async Task Rest_control_endpoints_accept_query_or_json()
    {
        Assert.Equal(HttpStatusCode.OK, (await _http.PostAsync("/api/control/strips/5/fader?value=0.3", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.PostAsJsonAsync("/api/control/strips/5/solo", new { on = true })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.PostAsJsonAsync("/api/control/bank", new { delta = 8 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsync("/api/control/strips/5/fader?value=3", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsync("/api/control/buttons/NOPE", null)).StatusCode);

        await Until(() => Task.FromResult(Emulator.Get("ch/05/mix/fader") is float f && Math.Abs(f - 0.3f) < 0.001f));
        await Until(() => Task.FromResult(Emulator.Get("-stat/solosw/05") is int s && s == 1));
        await Until(async () => (await _http.GetFromJsonAsync<StatusDto>("/api/status"))!.BankOffset == 8);

        var p = await _http.GetFromJsonAsync<JsonElement>("/api/parameters/ch/05/mix/fader");
        Assert.Equal(0.3, p.GetProperty("value").GetDouble(), 3);

        Assert.Equal(HttpStatusCode.OK, (await _http.PutAsJsonAsync("/api/parameters/iot:stage-lights/level", new { value = 0.7 })).StatusCode);
        await Until(async () =>
        {
            var devices = await _http.GetFromJsonAsync<List<IotDeviceDto>>("/api/iot/devices");
            return devices!.Single(d => d.Id == "stage-lights").Parameters.Single(x => x.Key == "level").Value is > 0.69 and < 0.71;
        });
    }

    [Fact]
    public async Task Server_sent_events_stream_feedback()
    {
        using var res = await _http.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("text/event-stream", res.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await res.Content.ReadAsStreamAsync());
        await _http.PostAsync("/api/control/strips/6/fader?value=0.6", null);
        using var cts = new CancellationTokenSource(5000);
        string? line;
        bool sawSurface = false, sawFader = false;
        while ((line = await reader.ReadLineAsync(cts.Token)) is not null && !sawFader)
        {
            if (line == "event: surface") sawSurface = true;
            if (line.StartsWith("data:") && line.Contains("\"strip\":6") && line.Contains("0.6")) sawFader = true;
        }
        Assert.True(sawSurface && sawFader);
    }
}
