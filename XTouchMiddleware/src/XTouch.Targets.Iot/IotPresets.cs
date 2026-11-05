namespace XTouch.Targets.Iot;

/// <summary>Ready-made definitions for common devices, so most users only set an IP address or topic.</summary>
public static class IotPresets
{
    public static IReadOnlyList<string> Names { get; } = ["tasmota-mqtt", "tasmota-http", "shelly-gen1", "shelly-gen2", "wled", "home-assistant"];

    /// <summary>Returns the device's driver and parameters with the preset applied (user parameters override preset ones by key).</summary>
    public static (IotDriver Driver, List<IotParameterOptions> Parameters) Resolve(IotDeviceOptions d)
    {
        var (driver, preset) = (d.Preset?.Trim().ToLowerInvariant()) switch
        {
            null or "" => (d.Driver ?? IotDriver.Virtual, new List<IotParameterOptions>()),
            "tasmota-mqtt" => (IotDriver.Mqtt, TasmotaMqtt()),
            "tasmota-http" => (IotDriver.Http, TasmotaHttp()),
            "shelly-gen1" => (IotDriver.Http, ShellyGen1()),
            "shelly-gen2" => (IotDriver.Http, ShellyGen2()),
            "wled" => (IotDriver.Http, Wled()),
            "home-assistant" => (IotDriver.Http, HomeAssistant(d)),
            var other => throw new ArgumentException($"Unknown IoT preset '{other}'. Known: {string.Join(", ", Names)}"),
        };
        if (d.Driver is { } explicitDriver && !string.IsNullOrEmpty(d.Preset) && explicitDriver != driver)
            throw new ArgumentException($"Device '{d.Id}': preset '{d.Preset}' uses the {driver} driver");

        var merged = preset.Where(p => d.Parameters.All(u => !string.Equals(u.Key, p.Key, StringComparison.OrdinalIgnoreCase))).ToList();
        merged.AddRange(d.Parameters);
        if (merged.Count == 0 && driver == IotDriver.Virtual)
        {
            merged.Add(new IotParameterOptions { Key = "power", Name = "Power", Kind = IotParameterKind.Toggle });
            merged.Add(new IotParameterOptions { Key = "level", Name = "Level", Kind = IotParameterKind.Continuous });
        }
        return (driver, merged);
    }

    // Tasmota over MQTT: cmnd/<topic>/POWER ON|OFF → stat/<topic>/POWER; Dimmer 0..100 reported in stat/<topic>/RESULT.
    private static List<IotParameterOptions> TasmotaMqtt() =>
    [
        new() { Key = "power", Name = "Power", Kind = IotParameterKind.Toggle,
            CommandTopic = "cmnd/{topic}/POWER", StateTopic = "stat/{topic}/POWER", QueryTopic = "cmnd/{topic}/POWER" },
        new() { Key = "dimmer", Name = "Dimmer", Kind = IotParameterKind.Continuous, Min = 0, Max = 100,
            CommandTopic = "cmnd/{topic}/Dimmer", StateTopic = "stat/{topic}/RESULT", StatePath = "Dimmer", QueryTopic = "cmnd/{topic}/Dimmer" },
    ];

    // Tasmota over HTTP: /cm?cmnd=Power%20On → {"POWER":"ON"}.
    private static List<IotParameterOptions> TasmotaHttp() =>
    [
        new() { Key = "power", Name = "Power", Kind = IotParameterKind.Toggle, StatePath = "POWER",
            On = new() { Path = "/cm?cmnd=Power%20On" }, Off = new() { Path = "/cm?cmnd=Power%20Off" }, Get = new() { Path = "/cm?cmnd=Power" } },
        new() { Key = "dimmer", Name = "Dimmer", Kind = IotParameterKind.Continuous, Min = 0, Max = 100, StatePath = "Dimmer",
            Set = new() { Path = "/cm?cmnd=Dimmer%20{value}" }, Get = new() { Path = "/cm?cmnd=Dimmer" } },
    ];

    // Shelly Gen1 relays: /relay/<channel>?turn=on → {"ison":true}.
    private static List<IotParameterOptions> ShellyGen1() =>
    [
        new() { Key = "power", Name = "Power", Kind = IotParameterKind.Toggle, StatePath = "ison",
            On = new() { Path = "/relay/{channel}?turn=on" }, Off = new() { Path = "/relay/{channel}?turn=off" }, Get = new() { Path = "/relay/{channel}" } },
    ];

    // Shelly Gen2+ (Plus/Pro) RPC: /rpc/Switch.Set?id=0&on=true; state from Switch.GetStatus → {"output":true}.
    private static List<IotParameterOptions> ShellyGen2() =>
    [
        new() { Key = "power", Name = "Power", Kind = IotParameterKind.Toggle, StatePath = "output",
            Set = new() { Path = "/rpc/Switch.Set?id={channel}&on={bool}" }, Get = new() { Path = "/rpc/Switch.GetStatus?id={channel}" } },
    ];

    // WLED JSON API: POST /json/state {"on":true} / {"bri":0..255}.
    private static List<IotParameterOptions> Wled() =>
    [
        new() { Key = "power", Name = "Power", Kind = IotParameterKind.Toggle, StatePath = "on",
            Set = new() { Method = "POST", Path = "/json/state", Body = "{\"on\":{bool}}" }, Get = new() { Path = "/json/state" } },
        new() { Key = "brightness", Name = "Brightness", Kind = IotParameterKind.Continuous, Min = 0, Max = 255, StatePath = "bri",
            Set = new() { Method = "POST", Path = "/json/state", Body = "{\"bri\":{value}}" }, Get = new() { Path = "/json/state" } },
    ];

    // Home Assistant REST API (needs Token = long-lived access token, Vars.entity = "light.stage").
    private static List<IotParameterOptions> HomeAssistant(IotDeviceOptions d)
    {
        var list = new List<IotParameterOptions>
        {
            new() { Key = "power", Name = "Power", Kind = IotParameterKind.Toggle, StatePath = "state", OnState = "on",
                On = new() { Method = "POST", Path = "/api/services/{domain}/turn_on", Body = "{\"entity_id\":\"{entity}\"}" },
                Off = new() { Method = "POST", Path = "/api/services/{domain}/turn_off", Body = "{\"entity_id\":\"{entity}\"}" },
                Get = new() { Path = "/api/states/{entity}" } },
        };
        if (d.Vars.TryGetValue("entity", out var entity) && entity.StartsWith("light.", StringComparison.OrdinalIgnoreCase))
        {
            list.Add(new() { Key = "brightness", Name = "Brightness", Kind = IotParameterKind.Continuous, Min = 0, Max = 255, StatePath = "attributes.brightness",
                Set = new() { Method = "POST", Path = "/api/services/light/turn_on", Body = "{\"entity_id\":\"{entity}\",\"brightness\":{value}}" },
                Get = new() { Path = "/api/states/{entity}" } });
        }
        return list;
    }
}
