using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Server;
using XTouch.Abstractions.Targets;

namespace XTouch.Targets.Iot.Tests;

public class IotAdapterTests
{
    private static async Task Until(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException();
            await Task.Delay(20);
        }
    }

    private static (IotAdapter Adapter, ConcurrentQueue<TargetEvent> Events, CancellationTokenSource Cts, Task Run) Start(IotOptions options, HttpMessageHandler? http = null)
    {
        var adapter = new IotAdapter(Options.Create(options), NullLogger<IotAdapter>.Instance, http);
        var events = new ConcurrentQueue<TargetEvent>();
        var cts = new CancellationTokenSource();
        var run = adapter.RunAsync(events.Enqueue, _ => { }, cts.Token);
        return (adapter, events, cts, run);
    }

    private static double? Last(ConcurrentQueue<TargetEvent> events, string address) =>
        events.OfType<ParameterChanged>().LastOrDefault(e => e.Address.Value == address)?.Value.Number;

    [Fact]
    public async Task Virtual_devices_store_and_echo_values()
    {
        var (adapter, events, cts, run) = Start(new IotOptions { Devices = [new() { Id = "lamp" }] }); // default power + level
        adapter.Send(new SetParameter("lamp/power", new ParameterValue(1)));
        adapter.Send(new SetParameter("lamp/level", new ParameterValue(1.7)));
        Assert.Equal(1, Last(events, "lamp/power"));
        Assert.Equal(1, Last(events, "lamp/level")); // clamped
        Assert.Contains(adapter.Devices(), d => d.Id == "lamp" && d.Online);
        cts.Cancel();
        await run;
    }

    [Fact]
    public void Invalid_devices_are_reported_not_thrown()
    {
        var adapter = new IotAdapter(Options.Create(new IotOptions
        {
            Devices = [new() { Id = "bad id" }, new() { Id = "plug", Preset = "shelly-gen1" }, new() { Id = "t", Preset = "tasmota-mqtt" }],
        }), NullLogger<IotAdapter>.Instance);
        Assert.Equal(3, adapter.ConfigurationErrors.Count);
        Assert.Empty(adapter.Devices());
    }

    [Fact]
    public async Task Shelly_gen1_preset_sends_the_right_requests_and_reads_state()
    {
        var http = new FakeHttp(req => req.RequestUri!.PathAndQuery switch
        {
            "/relay/1?turn=on" => "{\"ison\":true}",
            "/relay/1?turn=off" => "{\"ison\":false}",
            "/relay/1" => "{\"ison\":false}",
            _ => null,
        });
        var (adapter, events, cts, run) = Start(new IotOptions
        {
            PollInterval = TimeSpan.FromHours(1),
            Devices = [new() { Id = "plug", Preset = "shelly-gen1", BaseUrl = "http://shelly.local", Vars = { ["channel"] = "1" } }],
        }, http);

        await Until(() => http.Requests.Any(r => r.EndsWith("/relay/1"))); // initial poll
        adapter.Send(new SetParameter("plug/power", new ParameterValue(1)));
        await Until(() => Last(events, "plug/power") == 1);
        Assert.Contains("GET http://shelly.local/relay/1?turn=on", http.Requests);
        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Home_assistant_preset_uses_token_body_and_brightness_scale()
    {
        var http = new FakeHttp(req => req.RequestUri!.AbsolutePath switch
        {
            "/api/states/light.stage" => "{\"state\":\"on\",\"attributes\":{\"brightness\":128}}",
            _ => "[]",
        });
        var (adapter, events, cts, run) = Start(new IotOptions
        {
            PollInterval = TimeSpan.FromHours(1),
            Devices = [new() { Id = "stage", Preset = "home-assistant", BaseUrl = "http://ha:8123", Token = "secret", Vars = { ["entity"] = "light.stage" } }],
        }, http);

        await Until(() => Last(events, "stage/power") == 1 && Last(events, "stage/brightness") is > 0.5 and < 0.51);
        adapter.Send(new SetParameter("stage/brightness", new ParameterValue(1)));
        adapter.Send(new SetParameter("stage/power", new ParameterValue(0)));
        await Until(() => http.Bodies.Any(b => b.Contains("\"brightness\":255")) && http.Requests.Any(r => r.Contains("/turn_off")));
        Assert.All(http.Auth, a => Assert.Equal("Bearer secret", a));
        Assert.Contains(http.Bodies, b => b == "{\"entity_id\":\"light.stage\"}");
        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Unreachable_http_device_goes_offline()
    {
        var http = new FakeHttp(_ => throw new HttpRequestException("connection refused"));
        var (adapter, _, cts, run) = Start(new IotOptions
        {
            PollInterval = TimeSpan.FromHours(1),
            Devices = [new() { Id = "plug", Preset = "tasmota-http", BaseUrl = "http://10.0.0.9" }],
        }, http);
        await Until(() => adapter.Devices().Single().LastError is not null);
        Assert.False(adapter.Devices().Single().Online);
        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Fader_drags_are_coalesced_for_http_devices()
    {
        var gate = new SemaphoreSlim(0);
        var http = new FakeHttp(_ => { gate.Wait(2000); return "{}"; });
        var (adapter, _, cts, run) = Start(new IotOptions
        {
            PollInterval = TimeSpan.FromHours(1),
            Devices = [new() { Id = "led", Preset = "wled", BaseUrl = "http://wled" }],
        }, http);
        await Task.Delay(100);
        gate.Release(10); // let the initial polls through
        await Task.Delay(100);
        int before = http.Requests.Count;
        for (int i = 1; i <= 50; i++) adapter.Send(new SetParameter("led/brightness", new ParameterValue(i / 50.0)));
        gate.Release(100);
        await Until(() => http.Bodies.Contains("{\"bri\":255}"));
        await Task.Delay(100);
        Assert.InRange(http.Requests.Count - before, 1, 3); // first in-flight request + the latest value
        cts.Cancel();
        gate.Release(100);
        await run;
    }

    [Fact]
    public async Task Tasmota_mqtt_preset_publishes_commands_and_follows_state()
    {
        int port = FreePort();
        var serverFactory = new MqttServerFactory();
        using var server = serverFactory.CreateMqttServer(new MqttServerOptionsBuilder().WithDefaultEndpoint().WithDefaultEndpointPort(port)
            .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointBoundIPV6Address(IPAddress.None).Build());
        var published = new ConcurrentQueue<(string Topic, string Payload)>();
        server.InterceptingPublishAsync += e =>
        {
            published.Enqueue((e.ApplicationMessage.Topic, e.ApplicationMessage.ConvertPayloadToString() ?? ""));
            return Task.CompletedTask;
        };
        await server.StartAsync();

        var (adapter, events, cts, run) = Start(new IotOptions
        {
            Mqtt = new() { Host = "127.0.0.1", Port = port },
            Devices = [new() { Id = "hall", Preset = "tasmota-mqtt", Vars = { ["topic"] = "hall" } }],
        });

        await Until(() => adapter.Devices().Single().Online);
        await Until(() => published.Any(p => p.Topic == "cmnd/hall/POWER" && p.Payload == "")); // state query on connect

        adapter.Send(new SetParameter("hall/power", new ParameterValue(1)));
        adapter.Send(new SetParameter("hall/dimmer", new ParameterValue(0.4)));
        await Until(() => published.Any(p => p.Topic == "cmnd/hall/POWER" && p.Payload == "ON")
                       && published.Any(p => p.Topic == "cmnd/hall/Dimmer" && p.Payload == "40"));

        // The device reports its state:
        await server.InjectApplicationMessage(new InjectedMqttApplicationMessage(
            new MqttApplicationMessageBuilder().WithTopic("stat/hall/RESULT").WithPayload("{\"POWER\":\"ON\",\"Dimmer\":75}").Build()) { SenderClientId = "tasmota" });
        await server.InjectApplicationMessage(new InjectedMqttApplicationMessage(
            new MqttApplicationMessageBuilder().WithTopic("stat/hall/POWER").WithPayload("OFF").Build()) { SenderClientId = "tasmota" });
        await Until(() => Last(events, "hall/dimmer") == 0.75 && Last(events, "hall/power") == 0);

        cts.Cancel();
        await run;
        await server.StopAsync();
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>Records requests and answers from a function (null = 404).</summary>
    private sealed class FakeHttp(Func<HttpRequestMessage, string?> respond) : HttpMessageHandler
    {
        public ConcurrentQueue<string> RequestsQueue { get; } = new();
        public List<string> Requests => [.. RequestsQueue];
        public ConcurrentQueue<string> BodiesQueue { get; } = new();
        public List<string> Bodies => [.. BodiesQueue];
        public ConcurrentQueue<string> AuthQueue { get; } = new();
        public List<string> Auth => [.. AuthQueue];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestsQueue.Enqueue($"{request.Method} {request.RequestUri}");
            if (request.Content is not null) BodiesQueue.Enqueue(await request.Content.ReadAsStringAsync(ct));
            if (request.Headers.Authorization is { } a) AuthQueue.Enqueue(a.ToString());
            var body = await Task.Run(() => respond(request), ct);
            return body is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }
}

public class IotPollRaceTests
{
    [Fact]
    public async Task A_poll_that_started_before_a_set_cannot_revert_it()
    {
        var pollGate = new SemaphoreSlim(0);
        var http = new GatedHttp(pollGate);
        var adapter = new IotAdapter(Options.Create(new IotOptions
        {
            PollInterval = TimeSpan.FromHours(1),
            Devices = [new() { Id = "plug", Preset = "shelly-gen1", BaseUrl = "http://shelly" }],
        }), NullLogger<IotAdapter>.Instance, http);
        var events = new ConcurrentQueue<TargetEvent>();
        using var cts = new CancellationTokenSource();
        var run = adapter.RunAsync(events.Enqueue, _ => { }, cts.Token);

        while (http.Polls == 0) await Task.Delay(10);           // initial poll is in flight (will answer "off")
        adapter.Send(new SetParameter("plug/power", new ParameterValue(1)));
        while (!events.OfType<ParameterChanged>().Any(e => e.Value.Number == 1)) await Task.Delay(10);
        pollGate.Release();                                       // now the stale poll answers
        await Task.Delay(200);
        Assert.Equal(1, events.OfType<ParameterChanged>().Last(e => e.Address.Value == "plug/power").Value.Number);

        cts.Cancel();
        await run;
    }

    private sealed class GatedHttp(SemaphoreSlim pollGate) : HttpMessageHandler
    {
        public int Polls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Query.Contains("turn=on"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ison\":true}") };
            Interlocked.Increment(ref Polls);
            await pollGate.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ison\":false}") };
        }
    }
}
