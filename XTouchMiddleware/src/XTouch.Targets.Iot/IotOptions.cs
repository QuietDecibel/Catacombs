namespace XTouch.Targets.Iot;

/// <summary>Configuration section "Targets:Iot".</summary>
public sealed class IotOptions
{
    public List<IotDeviceOptions> Devices { get; set; } = [];
    public MqttBrokerOptions Mqtt { get; set; } = new();

    /// <summary>How often HTTP devices are polled for their state.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    public TimeSpan HttpTimeout { get; set; } = TimeSpan.FromSeconds(4);
}

public sealed class MqttBrokerOptions
{
    /// <summary>Broker host. Empty = MQTT disabled.</summary>
    public string Host { get; set; } = "";
    public int Port { get; set; } = 1883;
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string ClientId { get; set; } = "xtouch-middleware";
    public bool UseTls { get; set; }
}

public enum IotDriver { Virtual, Http, Mqtt }

public sealed class IotDeviceOptions
{
    /// <summary>Id used in addresses: "iot:&lt;id&gt;/&lt;parameter&gt;". Letters, digits, '-' and '_'.</summary>
    public string Id { get; set; } = "";
    public string? Name { get; set; }

    /// <summary>Built-in device type that fills in driver and parameters: tasmota-mqtt, tasmota-http, shelly-gen1, shelly-gen2, wled, home-assistant.</summary>
    public string? Preset { get; set; }

    public IotDriver? Driver { get; set; }

    /// <summary>HTTP devices: base URL, e.g. "http://192.168.1.60".</summary>
    public string? BaseUrl { get; set; }

    /// <summary>HTTP devices: bearer token (Home Assistant long-lived access token).</summary>
    public string? Token { get; set; }

    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Values for {placeholders} in topics, paths and bodies, e.g. "topic", "entity", "channel".</summary>
    public Dictionary<string, string> Vars { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Parameters; entries with the same key as a preset parameter replace it.</summary>
    public List<IotParameterOptions> Parameters { get; set; } = [];
}

public enum IotParameterKind { Toggle, Continuous, Text }

public sealed class IotParameterOptions
{
    public string Key { get; set; } = "";
    public string? Name { get; set; }
    public IotParameterKind Kind { get; set; } = IotParameterKind.Toggle;

    /// <summary>Device range for continuous values; the engine's 0..1 is scaled onto Min..Max.</summary>
    public double Min { get; set; }
    public double Max { get; set; } = 1;

    /// <summary>Path to the value in a JSON state document, e.g. "POWER", "attributes.brightness". Empty = whole payload.</summary>
    public string? StatePath { get; set; }

    /// <summary>Toggle: state text meaning "on" (case-insensitive). Default accepts on/true/1.</summary>
    public string? OnState { get; set; }

    // ----- HTTP -----
    public HttpActionOptions? Set { get; set; }
    public HttpActionOptions? On { get; set; }
    public HttpActionOptions? Off { get; set; }
    public HttpActionOptions? Get { get; set; }

    // ----- MQTT -----
    public string? CommandTopic { get; set; }
    public string? StateTopic { get; set; }
    /// <summary>Command payload template. Default "{value}" (continuous) or OnPayload/OffPayload (toggle).</summary>
    public string? Payload { get; set; }
    public string OnPayload { get; set; } = "ON";
    public string OffPayload { get; set; } = "OFF";
    /// <summary>Optional topic + payload that make the device publish its state (e.g. Tasmota: empty payload to the command topic).</summary>
    public string? QueryTopic { get; set; }
    public string QueryPayload { get; set; } = "";
    public bool Retain { get; set; }
}

public sealed class HttpActionOptions
{
    public string Method { get; set; } = "GET";
    /// <summary>Path relative to BaseUrl, or an absolute URL. Supports {placeholders}.</summary>
    public string Path { get; set; } = "";
    /// <summary>Optional request body template.</summary>
    public string? Body { get; set; }
    public string ContentType { get; set; } = "application/json";
}
