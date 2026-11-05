# 14. IoT devices

The `iot` target lets the X-Touch, IP controllers and the UI switch and dim
smart devices alongside the mixer: stage and house lights, smart plugs, haze
machines on a relay, and anything Home Assistant controls.

## 14.1 How it fits

- Devices are configured in the service under `Targets:Iot:Devices`.
- Each device has parameters, e.g. `power` (toggle) and `brightness` (continuous 0..1).
- Their engine address is **`iot:<device>/<parameter>`**, e.g. `iot:stage-lights/power`.
- Profiles bind controls to them with `"target": "iot"`:

```json
"buttons": {
  "F7": { "target": "iot", "address": "stage-lights/power", "converter": "toggle", "mode": "Toggle" },
  "F8": { "target": "iot", "address": "house-lights/power", "converter": "toggle", "mode": "Toggle" }
}
```

The built-in `x32-default` profile already maps **F7** and **F8** like this. The
button LEDs follow the real device state, including changes made elsewhere such
as a wall switch or the Home Assistant app.

- IP controllers set them with `SET iot:stage-lights/power ON` (TCP), `/xtouch/param/iot:stage-lights/power 1` (OSC), or `PUT /api/parameters/iot:stage-lights/power` (HTTP).
- The UI's **Devices** tab shows every device with live switches and sliders.

## 14.2 Drivers and presets

| Driver | For | Needs |
|--------|-----|-------|
| `Virtual` | Testing and demos; stores values only | — |
| `Http` | Devices with an HTTP API | `BaseUrl` |
| `Mqtt` | Devices on an MQTT broker | `Targets:Iot:Mqtt:Host` |

Presets fill in the parameters for common devices, so usually only an address is needed:

| Preset | Driver | Parameters | You set |
|--------|--------|------------|---------|
| `tasmota-mqtt` | Mqtt | `power`, `dimmer` | `Vars.topic` |
| `tasmota-http` | Http | `power`, `dimmer` | `BaseUrl` |
| `shelly-gen1` | Http | `power` | `BaseUrl`, optional `Vars.channel` (relay, default 0) |
| `shelly-gen2` | Http | `power` (Plus/Pro RPC) | `BaseUrl`, optional `Vars.channel` |
| `wled` | Http | `power`, `brightness` | `BaseUrl` |
| `home-assistant` | Http | `power`; `brightness` for `light.*` entities | `BaseUrl`, `Token`, `Vars.entity` |

HTTP devices are polled every `PollInterval` (default 5 s). MQTT devices update
as soon as they publish their state.

## 14.3 Examples (`appsettings.Local.json` next to the service)

```json
{
  "Targets": {
    "Iot": {
      "Mqtt": { "Host": "192.168.1.10", "Port": 1883, "Username": "xtouch", "Password": "…" },
      "Devices": [
        { "Id": "stage-lights", "Name": "Stage lights", "Preset": "tasmota-mqtt", "Vars": { "topic": "stage" } },
        { "Id": "house-lights", "Name": "House lights", "Preset": "shelly-gen2", "BaseUrl": "http://192.168.1.61" },
        { "Id": "led-wall",     "Name": "LED wall",     "Preset": "wled",        "BaseUrl": "http://192.168.1.62" },
        { "Id": "haze",         "Name": "Haze relay",   "Preset": "shelly-gen1", "BaseUrl": "http://192.168.1.63", "Vars": { "channel": "1" } }
      ]
    }
  }
}
```

### Home Assistant

Create a long-lived access token in Home Assistant (your profile → Security). Then:

```json
{ "Id": "stage-wash", "Name": "Stage wash", "Preset": "home-assistant",
  "BaseUrl": "http://homeassistant.local:8123", "Token": "eyJ…", "Vars": { "entity": "light.stage_wash" } }
```

Anything Home Assistant can control becomes available this way, including
Zigbee, Z-Wave, Matter and Bluetooth devices. That makes it the recommended
bridge for those technologies (see [doc 12](12-bluetooth.md)).

### Custom HTTP device

```json
{ "Id": "projector", "Name": "Projector", "Driver": "Http", "BaseUrl": "http://192.168.1.70",
  "Headers": { "X-Api-Key": "…" },
  "Parameters": [
    { "Key": "power", "Kind": "Toggle",
      "On":  { "Method": "POST", "Path": "/api/power", "Body": "{\"state\":\"on\"}" },
      "Off": { "Method": "POST", "Path": "/api/power", "Body": "{\"state\":\"off\"}" },
      "Get": { "Path": "/api/status" }, "StatePath": "power", "OnState": "on" },
    { "Key": "shutter", "Kind": "Continuous", "Min": 0, "Max": 100,
      "Set": { "Method": "POST", "Path": "/api/shutter?level={value}" },
      "Get": { "Path": "/api/status" }, "StatePath": "shutter.level" } ] }
```

### Custom MQTT device

```json
{ "Id": "fan", "Driver": "Mqtt",
  "Parameters": [
    { "Key": "power", "Kind": "Toggle", "CommandTopic": "home/fan/set", "StateTopic": "home/fan/state",
      "OnPayload": "on", "OffPayload": "off" },
    { "Key": "speed", "Kind": "Continuous", "Min": 0, "Max": 3,
      "CommandTopic": "home/fan/speed/set", "StateTopic": "home/fan/state", "StatePath": "speed" } ] }
```

## 14.4 Reference

**Template placeholders** (in paths, bodies, topics, payloads and headers):

| Placeholder | Meaning |
|-------------|---------|
| `{value}` | Value in device units: `Min..Max` for continuous parameters, `1`/`0` for toggles |
| `{normalized}` | 0..1 |
| `{percent}` | 0..100 |
| `{byte}` | 0..255 |
| `{bool}` | `true` / `false` |
| `{onoff}` / `{ONOFF}` | `on`/`off`, `ON`/`OFF` |
| `{text}` | Text parameters |
| `{<var>}` | Any `Vars` entry, plus `{id}`, `{channel}` (default 0) and `{domain}` (from `entity`) |

**Reading state:**
- `StatePath` is a dot path into a JSON response or payload, e.g. `POWER`, `attributes.brightness` or `lights.0.on`. Without it, the whole body is read.
- Toggles accept `on/off`, `true/false` and `1/0`. Set `OnState` for anything else.

**Behavior:**
- During a fader drag only the newest value is sent once the previous HTTP request finishes, so slow devices are never flooded.
- An HTTP device that does not answer is shown offline with the error in the Devices tab and in `GET /api/iot/devices`. The rest of the service is unaffected.

**Invalid device configuration** is logged at startup and the device is skipped.

**API:** `GET /api/iot/devices` returns devices with live values; `GET /api/iot/presets` lists the presets.

**Code:** `src/XTouch.Targets.Iot` (`IotAdapter`, `IotPresets`, `IotValues`). The
tests in `tests/XTouch.Targets.Iot.Tests` cover the HTTP presets with a fake
HTTP server and the MQTT driver with a real in-process MQTT broker.
