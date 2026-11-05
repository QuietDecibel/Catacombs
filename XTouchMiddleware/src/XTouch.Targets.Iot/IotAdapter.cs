using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MQTTnet;
using XTouch.Abstractions.Targets;

namespace XTouch.Targets.Iot;

public sealed record IotParameterInfo(string Key, string Name, IotParameterKind Kind, double? Value, string? Text);
public sealed record IotDeviceInfo(string Id, string Name, string Driver, string? Preset, bool Online, string? LastError, IReadOnlyList<IotParameterInfo> Parameters);

/// <summary>
/// IoT target ("iot"): smart plugs, lights and anything reachable over HTTP or MQTT, plus virtual devices for testing.
/// Addresses are "&lt;device&gt;/&lt;parameter&gt;"; in profiles and IP commands they are written "iot:&lt;device&gt;/&lt;parameter&gt;".
/// Values exchanged with the engine are normalized: toggles 0/1, continuous 0..1.
/// </summary>
public sealed partial class IotAdapter : ITargetAdapter
{
    public const string AdapterId = "iot";

    private sealed class Device
    {
        public required IotDeviceOptions Options { get; init; }
        public required IotDriver Driver { get; init; }
        public required Dictionary<string, IotParameterOptions> Parameters { get; init; }
        public required Dictionary<string, string> Vars { get; init; }
        public ConcurrentDictionary<string, ParameterValue> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>When each parameter was last set (Stopwatch ticks). Poll results that started earlier are stale.</summary>
        public ConcurrentDictionary<string, long> LastSet { get; } = new(StringComparer.OrdinalIgnoreCase);
        public volatile bool Online;
        public volatile string? LastError;
    }

    private readonly IotOptions _opt;
    private readonly ILogger<IotAdapter> _log;
    private readonly HttpClient _http;
    private readonly Dictionary<string, Device> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _configErrors = [];
    private readonly ConcurrentDictionary<string, double?> _pendingHttp = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _httpWorkers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(Device Device, IotParameterOptions Parameter)>> _stateTopics = new(StringComparer.Ordinal);
    private Action<TargetEvent>? _sink;
    private IMqttClient? _mqtt;
    private CancellationToken _ct;

    public IotAdapter(IOptions<IotOptions> options, ILogger<IotAdapter> log, HttpMessageHandler? httpHandler = null)
    {
        _opt = options.Value;
        _log = log;
        _http = httpHandler is null ? new HttpClient() : new HttpClient(httpHandler);
        _http.Timeout = _opt.HttpTimeout;
        foreach (var d in _opt.Devices) AddDevice(d);
    }

    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex IdPattern();

    private void AddDevice(IotDeviceOptions d)
    {
        try
        {
            if (!IdPattern().IsMatch(d.Id)) throw new ArgumentException($"device id '{d.Id}' may contain only letters, digits, '-' and '_'");
            if (_devices.ContainsKey(d.Id)) throw new ArgumentException($"duplicate device id '{d.Id}'");
            var (driver, parameters) = IotPresets.Resolve(d);
            if (driver == IotDriver.Http && string.IsNullOrWhiteSpace(d.BaseUrl)) throw new ArgumentException($"device '{d.Id}' needs BaseUrl");
            if (driver == IotDriver.Mqtt && string.IsNullOrWhiteSpace(_opt.Mqtt.Host)) throw new ArgumentException($"device '{d.Id}' needs Targets:Iot:Mqtt:Host");

            var vars = new Dictionary<string, string>(d.Vars, StringComparer.OrdinalIgnoreCase);
            vars.TryAdd("channel", "0");
            vars.TryAdd("id", d.Id);
            if (vars.TryGetValue("entity", out var entity) && entity.Contains('.')) vars.TryAdd("domain", entity[..entity.IndexOf('.')]);

            var device = new Device
            {
                Options = d,
                Driver = driver,
                Parameters = parameters.ToDictionary(p => p.Key, StringComparer.OrdinalIgnoreCase),
                Vars = vars,
                Online = driver == IotDriver.Virtual,
            };
            _devices[d.Id] = device;

            if (driver == IotDriver.Mqtt)
            {
                foreach (var p in parameters.Where(p => p.StateTopic is not null))
                {
                    var topic = IotValues.Expand(p.StateTopic!, vars);
                    if (!_stateTopics.TryGetValue(topic, out var list)) _stateTopics[topic] = list = [];
                    list.Add((device, p));
                }
            }
            if (driver == IotDriver.Virtual)
                foreach (var p in parameters) device.Values[p.Key] = p.Kind == IotParameterKind.Text ? ParameterValue.OfText("") : new ParameterValue(0);
        }
        catch (ArgumentException ex)
        {
            _configErrors.Add(ex.Message);
            _log.LogError("IoT configuration: {Error}", ex.Message);
        }
    }

    public string Id => AdapterId;
    public string DisplayName => $"IoT ({_devices.Count} device{(_devices.Count == 1 ? "" : "s")})";
    public bool IsConnected => _sink is not null;
    public IReadOnlyList<string> ConfigurationErrors => _configErrors;

    public TargetCatalog Catalog => new(
        _devices.Values.Select(d => new CatalogChannel(d.Options.Id, d.Options.Name ?? d.Options.Id,
            d.Parameters.Values.Select(p => new CatalogParameter(p.Key, $"{d.Options.Id}/{p.Key}", p.Kind switch
            {
                IotParameterKind.Toggle => ParameterKind.Toggle,
                IotParameterKind.Text => ParameterKind.Text,
                _ => ParameterKind.Continuous,
            })).ToList())).ToList(),
        []);

    public IReadOnlyList<IotDeviceInfo> Devices() => _devices.Values.Select(d => new IotDeviceInfo(
        d.Options.Id, d.Options.Name ?? d.Options.Id, d.Driver.ToString(), d.Options.Preset, d.Online, d.LastError,
        d.Parameters.Values.Select(p => new IotParameterInfo(p.Key, p.Name ?? p.Key, p.Kind,
            d.Values.TryGetValue(p.Key, out var v) && v.Text is null ? v.Number : null,
            d.Values.TryGetValue(p.Key, out var t) ? t.Text : null)).ToList())).ToList();

    public async Task RunAsync(Action<TargetEvent> sink, Action<bool> connectionChanged, CancellationToken ct)
    {
        _ct = ct;
        _sink = sink;
        _log.LogInformation("IoT adapter started with {Count} device(s)", _devices.Count);
        connectionChanged(true);
        foreach (var d in _devices.Values.Where(d => d.Driver == IotDriver.Virtual))
            foreach (var (key, value) in d.Values) Emit(d, key, value);

        var tasks = new List<Task> { PollLoop(ct) };
        if (_devices.Values.Any(d => d.Driver == IotDriver.Mqtt)) tasks.Add(MqttLoop(ct));
        try { await Task.WhenAll(tasks); }
        catch (OperationCanceledException) { }
        finally
        {
            _sink = null;
        }
    }

    public void Send(TargetCommand command)
    {
        var address = command switch { SetParameter s => s.Address, QueryParameter q => q.Address, _ => default };
        if (!TryResolve(address.Value, out var device, out var parameter))
        {
            _log.LogWarning("IoT: unknown device parameter '{Address}'", address.Value);
            return;
        }

        switch (command)
        {
            case SetParameter s:
                Set(device, parameter, s.Value);
                break;
            case QueryParameter:
                Query(device, parameter);
                break;
        }
    }

    public void SyncAll()
    {
        foreach (var d in _devices.Values)
            foreach (var p in d.Parameters.Values) Query(d, p);
    }

    private bool TryResolve(string address, out Device device, out IotParameterOptions parameter)
    {
        device = null!;
        parameter = null!;
        int slash = address.IndexOf('/');
        if (slash <= 0) return false;
        if (!_devices.TryGetValue(address[..slash], out var d)) return false;
        if (!d.Parameters.TryGetValue(address[(slash + 1)..], out var p)) return false;
        device = d;
        parameter = p;
        return true;
    }

    private void Set(Device d, IotParameterOptions p, ParameterValue value)
    {
        d.LastSet[p.Key] = System.Diagnostics.Stopwatch.GetTimestamp();
        switch (d.Driver)
        {
            case IotDriver.Virtual:
                Emit(d, p.Key, Normalize(p, value));
                break;

            case IotDriver.Http:
                if (p.Kind == IotParameterKind.Text)
                {
                    _ = SendHttpAsync(d, p, null, value.Text ?? "");
                    break;
                }
                // Latest value wins: a fader drag produces many sets, only the newest is sent once the previous request finishes.
                var key = $"{d.Options.Id}/{p.Key}";
                _pendingHttp[key] = Normalize(p, value).Number;
                if (_httpWorkers.TryAdd(key, 0)) _ = Task.Run(() => HttpSetWorker(d, p, key));
                break;

            case IotDriver.Mqtt:
                PublishSet(d, p, value);
                break;
        }
    }

    private static ParameterValue Normalize(IotParameterOptions p, ParameterValue v) => p.Kind switch
    {
        IotParameterKind.Toggle => new ParameterValue(v.Number >= 0.5 ? 1 : 0),
        IotParameterKind.Continuous => new ParameterValue(Math.Clamp(v.Number, 0, 1)),
        _ => ParameterValue.OfText(v.Text ?? v.ToString()),
    };

    private void Query(Device d, IotParameterOptions p)
    {
        switch (d.Driver)
        {
            case IotDriver.Virtual:
                if (d.Values.TryGetValue(p.Key, out var v)) Emit(d, p.Key, v, force: true);
                break;
            case IotDriver.Http when p.Get is not null:
                _ = PollParameterAsync(d, p);
                break;
            case IotDriver.Mqtt when p.QueryTopic is not null:
                _ = PublishAsync(IotValues.Expand(p.QueryTopic, d.Vars), p.QueryPayload, retain: false);
                break;
            default:
                if (d.Values.TryGetValue(p.Key, out var known)) Emit(d, p.Key, known, force: true);
                break;
        }
    }

    private void Emit(Device d, string key, ParameterValue value, bool force = false)
    {
        bool changed = !d.Values.TryGetValue(key, out var old) || old != value;
        d.Values[key] = value;
        if (changed || force) _sink?.Invoke(new ParameterChanged($"{d.Options.Id}/{key}", value));
    }

    // =====================================================================
    // HTTP
    // =====================================================================

    private async Task HttpSetWorker(Device d, IotParameterOptions p, string key)
    {
        try
        {
            while (_pendingHttp.TryRemove(key, out var pending) && pending is { } n)
                await SendHttpAsync(d, p, n, null);
        }
        finally
        {
            _httpWorkers.TryRemove(key, out _);
            if (_pendingHttp.ContainsKey(key) && _httpWorkers.TryAdd(key, 0)) _ = Task.Run(() => HttpSetWorker(d, p, key)); // raced with a new value
        }
    }

    private async Task SendHttpAsync(Device d, IotParameterOptions p, double? normalized, string? text)
    {
        var action = p.Kind == IotParameterKind.Toggle && normalized is { } t
            ? (t >= 0.5 ? p.On : p.Off) ?? p.Set
            : p.Set;
        if (action is null)
        {
            _log.LogWarning("IoT: {Device}/{Param} has no HTTP action for setting a value", d.Options.Id, p.Key);
            return;
        }

        var (ok, body) = await RequestAsync(d, action, p, normalized, text);
        if (!ok) return;
        double? state = body is not null && p.StatePath is not null ? IotValues.ParseState(p, body) : null;
        if (state is { } s) Emit(d, p.Key, new ParameterValue(s));
        else if (normalized is { } n) Emit(d, p.Key, new ParameterValue(p.Kind == IotParameterKind.Toggle ? (n >= 0.5 ? 1 : 0) : n));
        else if (text is not null) Emit(d, p.Key, ParameterValue.OfText(text));
    }

    /// <summary>True if the parameter was set after a poll that started at <paramref name="pollStarted"/>, so its result is stale.</summary>
    private static bool SetSince(Device d, string key, long pollStarted) => d.LastSet.TryGetValue(key, out var t) && t >= pollStarted;

    private async Task PollParameterAsync(Device d, IotParameterOptions p)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        var (ok, body) = await RequestAsync(d, p.Get!, p, null, null);
        if (!ok || body is null || SetSince(d, p.Key, started)) return;
        if (p.Kind == IotParameterKind.Text)
        {
            var text = p.StatePath is null ? body.Trim() : IotValues.ReadJsonPath(body, p.StatePath, out _) ?? "";
            Emit(d, p.Key, ParameterValue.OfText(text));
        }
        else if (IotValues.ParseState(p, body) is { } v)
        {
            Emit(d, p.Key, new ParameterValue(v));
        }
    }

    private async Task<(bool Ok, string? Body)> RequestAsync(Device d, HttpActionOptions action, IotParameterOptions p, double? normalized, string? text)
    {
        try
        {
            var path = IotValues.Expand(action.Path, d.Vars, p, normalized, text);
            var url = Uri.TryCreate(path, UriKind.Absolute, out var abs) && abs.Scheme.StartsWith("http", StringComparison.Ordinal)
                ? abs
                : new Uri(new Uri(d.Options.BaseUrl!.TrimEnd('/') + "/"), path.TrimStart('/'));
            using var req = new HttpRequestMessage(new HttpMethod(action.Method.ToUpperInvariant()), url);
            if (action.Body is not null)
                req.Content = new StringContent(IotValues.Expand(action.Body, d.Vars, p, normalized, text), Encoding.UTF8, action.ContentType);
            if (!string.IsNullOrEmpty(d.Options.Token)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", d.Options.Token);
            foreach (var (k, v) in d.Options.Headers) req.Headers.TryAddWithoutValidation(k, IotValues.Expand(v, d.Vars));

            using var res = await _http.SendAsync(req, _ct);
            var body = await res.Content.ReadAsStringAsync(_ct);
            if (!res.IsSuccessStatusCode)
            {
                SetOnline(d, false, $"HTTP {(int)res.StatusCode} from {url.GetLeftPart(UriPartial.Path)}");
                return (false, null);
            }
            SetOnline(d, true, null);
            return (true, body);
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested)
        {
            return (false, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            SetOnline(d, false, ex is TaskCanceledException ? "timed out" : ex.Message);
            return (false, null);
        }
    }

    private void SetOnline(Device d, bool online, string? error)
    {
        if (d.Online != online)
        {
            if (online) _log.LogInformation("IoT device '{Device}' is online", d.Options.Id);
            else _log.LogWarning("IoT device '{Device}' is offline: {Error}", d.Options.Id, error);
        }
        d.Online = online;
        d.LastError = error;
    }

    private async Task PollLoop(CancellationToken ct)
    {
        var httpDevices = _devices.Values.Where(d => d.Driver == IotDriver.Http).ToList();
        if (httpDevices.Count == 0) { await Task.Delay(Timeout.Infinite, ct); return; }
        using var timer = new PeriodicTimer(_opt.PollInterval);
        do
        {
            foreach (var d in httpDevices)
            {
                // Several parameters often read the same URL (e.g. WLED /json/state): fetch each distinct URL once.
                foreach (var group in d.Parameters.Values.Where(p => p.Get is not null).GroupBy(p => p.Get!.Method + " " + IotValues.Expand(p.Get!.Path, d.Vars)))
                {
                    var first = group.First();
                    long started = System.Diagnostics.Stopwatch.GetTimestamp();
                    var (ok, body) = await RequestAsync(d, first.Get!, first, null, null);
                    if (!ok || body is null) break; // device unreachable: skip its other URLs this round
                    foreach (var p in group)
                        if (p.Kind != IotParameterKind.Text && !SetSince(d, p.Key, started) && IotValues.ParseState(p, body) is { } v)
                            Emit(d, p.Key, new ParameterValue(v));
                }
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    // =====================================================================
    // MQTT
    // =====================================================================

    private async Task MqttLoop(CancellationToken ct)
    {
        var b = _opt.Mqtt;
        var factory = new MqttClientFactory();
        using var client = factory.CreateMqttClient();
        client.ApplicationMessageReceivedAsync += e =>
        {
            OnMqttMessage(e.ApplicationMessage.Topic, e.ApplicationMessage.ConvertPayloadToString() ?? "");
            return Task.CompletedTask;
        };

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var builder = new MqttClientOptionsBuilder().WithTcpServer(b.Host, b.Port).WithClientId(b.ClientId).WithCleanSession();
                if (!string.IsNullOrEmpty(b.Username)) builder = builder.WithCredentials(b.Username, b.Password);
                if (b.UseTls) builder = builder.WithTlsOptions(o => o.UseTls());
                await client.ConnectAsync(builder.Build(), ct);
                _mqtt = client;
                _log.LogInformation("IoT: connected to MQTT broker {Host}:{Port}", b.Host, b.Port);

                if (_stateTopics.Count > 0)
                {
                    var sub = factory.CreateSubscribeOptionsBuilder();
                    foreach (var topic in _stateTopics.Keys) sub = sub.WithTopicFilter(topic);
                    await client.SubscribeAsync(sub.Build(), ct);
                }
                foreach (var d in _devices.Values.Where(d => d.Driver == IotDriver.Mqtt))
                {
                    SetOnline(d, true, null);
                    foreach (var p in d.Parameters.Values.Where(p => p.QueryTopic is not null))
                        await PublishAsync(IotValues.Expand(p.QueryTopic!, d.Vars), p.QueryPayload, retain: false);
                }

                while (client.IsConnected && !ct.IsCancellationRequested) await Task.Delay(1000, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "MQTT connection failed");
            }
            _mqtt = null;
            foreach (var d in _devices.Values.Where(d => d.Driver == IotDriver.Mqtt)) SetOnline(d, false, $"MQTT broker {b.Host}:{b.Port} not reachable");
            try { await Task.Delay(3000, ct); } catch (OperationCanceledException) { break; }
        }
        if (client.IsConnected) await client.DisconnectAsync();
    }

    private void OnMqttMessage(string topic, string payload)
    {
        if (!_stateTopics.TryGetValue(topic, out var targets)) return;
        foreach (var (d, p) in targets)
        {
            if (p.Kind == IotParameterKind.Text)
            {
                var text = p.StatePath is null ? payload : IotValues.ReadJsonPath(payload, p.StatePath, out var found) ?? (found ? "" : null);
                if (text is not null) Emit(d, p.Key, ParameterValue.OfText(text));
            }
            else if (IotValues.ParseState(p, payload) is { } v)
            {
                Emit(d, p.Key, new ParameterValue(v));
            }
        }
    }

    private void PublishSet(Device d, IotParameterOptions p, ParameterValue value)
    {
        if (p.CommandTopic is null)
        {
            _log.LogWarning("IoT: {Device}/{Param} has no CommandTopic", d.Options.Id, p.Key);
            return;
        }
        var v = Normalize(p, value);
        string payload = p.Kind switch
        {
            IotParameterKind.Toggle when p.Payload is null => v.Number >= 0.5 ? p.OnPayload : p.OffPayload,
            IotParameterKind.Text => IotValues.Expand(p.Payload ?? "{text}", d.Vars, p, null, v.Text),
            _ => IotValues.Expand(p.Payload ?? "{value}", d.Vars, p, v.Number),
        };
        _ = PublishAsync(IotValues.Expand(p.CommandTopic, d.Vars), payload, p.Retain);
        if (p.StateTopic is null) Emit(d, p.Key, v); // no state feedback: assume it worked
    }

    private async Task PublishAsync(string topic, string payload, bool retain)
    {
        var client = _mqtt;
        if (client is null || !client.IsConnected)
        {
            _log.LogWarning("IoT: MQTT not connected; dropped publish to {Topic}", topic);
            return;
        }
        try
        {
            var msg = new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(payload).WithRetainFlag(retain).Build();
            await client.PublishAsync(msg, _ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "IoT: MQTT publish to {Topic} failed", topic);
        }
    }

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        return ValueTask.CompletedTask;
    }
}
