# 13. IP control (OSC, TCP text, HTTP)

Third-party IP controllers can drive the surface and any target parameter, and
receive feedback, in three ways. All three go through the same validation
(`ControlActions`) and the same engine as the X-Touch, so the hardware, the UI
and every controller stay in sync.

| Interface | Best for | Default | Enable with |
|-----------|----------|---------|-------------|
| **OSC** (UDP) | TouchOSC, Lemur, QLab, Q-SYS, Companion, Max | port 9000, off | `Control:Osc:Enabled = true` |
| **Text protocol** (TCP) | Crestron, AMX, Extron, RTI, Bitfocus Companion "generic TCP" | port 9100, off | `Control:Tcp:Enabled = true` |
| **HTTP** (REST + Server-Sent Events) | Companion HTTP, Node-RED, Home Assistant, scripts | on the API port (5280) | `Api:Url` on a LAN address + `Api:Token` |

Strip numbers are **1–8** (left to right, as printed on the X-Touch) and refer
to the **current bank**. To address a mixer channel regardless of bank, set the
parameter directly (`SET ch/12/mix/fader 0.5`). Values are **0..1** unless noted.

## 13.1 Configuration

```json
{
  "Control": {
    "Osc": {
      "Enabled": true,
      "Bind": "0.0.0.0",
      "Port": 9000,
      "ReplyPort": 0,
      "FeedbackTargets": [ "192.168.1.40:9001" ],
      "AllowedClients": [ "192.168.1.40" ],
      "SendMeters": true
    },
    "Tcp": {
      "Enabled": true,
      "Bind": "0.0.0.0",
      "Port": 9100,
      "Token": "change-me",
      "AllowedClients": []
    }
  }
}
```

- `ReplyPort` (OSC): send feedback to this port on the client instead of the port it sent from. TouchOSC usually sends from one port and listens on another, so set this to its "receive" port.
- `FeedbackTargets` (OSC): devices that should get feedback before they have sent anything.
- `AllowedClients`: optional IP allow-list. **OSC has no authentication**, so on a shared network use the allow-list or bind to a dedicated control VLAN.
- `Token` (TCP): clients must send `AUTH <token>` first.

## 13.2 OSC address space

Incoming (controller → service). All addresses start with `/xtouch`.

| Address | Argument | Effect |
|---------|----------|--------|
| `/xtouch/strip/{1-8}/fader` | float 0..1 | Move strip fader |
| `/xtouch/strip/{n}/mute` · `solo` · `rec` · `select` | 1 / 0 (none = toggle) | Set or toggle the button |
| `/xtouch/strip/{n}/encoder` | float 0..1 | Set the encoder's current-layer value |
| `/xtouch/strip/{n}/encoder/delta` | int steps | Turn the encoder (+ clockwise) |
| `/xtouch/strip/{n}/encoder/push` | 1 (0 ignored) | Push the encoder (resets to default) |
| `/xtouch/master/fader` | float 0..1 | Master fader |
| `/xtouch/button/{NAME}` | 1 = down, 0 = up, none = press+release | Any X-Touch button: `F1`…`F8`, `PLAY`, `STOP`, `PAN`, `BANK_LEFT`… (`GET /api/reference` lists all) |
| `/xtouch/bank` | int | Bank offset (0 = channels 1–8) |
| `/xtouch/bank/next` · `/prev`, `/xtouch/channel/next` · `/prev` | 1 (0 ignored) | Page by 8 / shift by 1 |
| `/xtouch/layer` | string | Encoder layer (`pan`, `trim`, `send1`…) |
| `/xtouch/layer/{id}` | 1 | Same, for a plain button |
| `/xtouch/param/{address}` | float / int / string | Set any target parameter, e.g. `/xtouch/param/ch/12/mix/fader 0.5`, `/xtouch/param/iot:stage-lights/power 1` |
| `/xtouch/subscribe/params` | 1 / 0 | Also receive every parameter change |
| `/xtouch/refresh` | — | Resend the full state |
| `/xtouch/ping` | — | Replies `/xtouch/pong` |
| `/xtouch/selftest` | — | Run the surface self-test |

Outgoing feedback (service → every registered client, at most 30 times a second, changes only):

`/xtouch/strip/{n}/fader` f, `/encoder` f, `/mute` · `/solo` · `/rec` · `/select` i,
`/name` s, `/value` s, `/color` s (`Red`, `Green`… as on the scribble strip), `/meter` f,
`/xtouch/master/fader` f, `/xtouch/button/{NAME}` i (LED lit), `/xtouch/display` s,
`/xtouch/bank` i, `/xtouch/layer` s, `/xtouch/param/{address}` (if subscribed), and
`/xtouch/error` s when a message was rejected.

**TouchOSC example:** a fader with OSC address `/xtouch/strip/1/fader`, a toggle
button `/xtouch/strip/1/mute`, a label `/xtouch/strip/1/name`. Set the TouchOSC
connection's host to the service PC, send port 9000, and receive port to
`Control:Osc:ReplyPort`.

## 13.3 TCP text protocol

Connect with any TCP client (e.g. `nc 192.168.1.20 9100`).

- One command per line, terminated with CR LF or LF.
- Words are separated by spaces and are not case-sensitive.
- Text containing spaces goes in double quotes, with `\"` for a literal quote.

The server greets with `XTOUCH-MIDDLEWARE 1 READY`, followed by ` AUTH-REQUIRED` when a token is set.

| Command | Reply |
|---------|-------|
| `FADER <1-8> <0-1>`, `FADER MASTER <0-1>`, `MASTER <0-1>` | `OK` / `ERR …` |
| `MUTE <1-8> [ON\|OFF\|TOGGLE]` (also `SOLO`, `REC`, `SELECT`) | `OK` |
| `ENCODER <1-8> <0-1>` absolute, `ENCODER <1-8> +3` / `-2` relative | `OK` |
| `PUSH <1-8>` | `OK` |
| `PRESS <button>`, `BUTTON <button> DOWN\|UP` | `OK` |
| `BANK <offset>`, `BANK +8`, `BANK -1`, `BANK` (query) | `OK` / `BANK 8` |
| `LAYER <id>` | `OK` |
| `SET <address> <value>` (number, `ON`/`OFF`, or text) | `OK` |
| `GET <address>` | `PARAM ch/01/mix/fader 0.75` |
| `GET FADER 3` (also `ENCODER`, `MUTE`, `SOLO`, `REC`, `SELECT`, `NAME`, `VALUE`, `COLOR`, `METER`), `GET MASTER`, `GET DISPLAY`, `GET BUTTON F1`, `GET BANK`, `GET LAYER` | e.g. `FADER 3 0.5`, `NAME 3 "Snare"` |
| `SURFACE` | Every feedback line, then `OK` |
| `STATUS` | `STATUS surface=on targets=x32:on,iot:on profile=x32-default bank=0 channels=56 layer=pan` |
| `SUBSCRIBE [SURFACE] [PARAMS] [METERS]` | `OK`, then a full state dump and live changes |
| `UNSUBSCRIBE`, `PING` → `PONG`, `HELP`, `AUTH <token>`, `QUIT` → `BYE` | |

Feedback lines (when subscribed) use the same format as `GET` replies:
- `FADER 3 0.5`, `MASTER 0.75`, `ENCODER 3 0.5`
- `MUTE 3 ON`, `SOLO 3 OFF`, `REC 3 OFF`, `SELECT 3 OFF`
- `NAME 3 "Snare"`, `VALUE 3 "-10.0"`, `COLOR 3 Red`, `METER 3 0.58`
- `BUTTON F1 ON`, `DISPLAY "PA  CH  1- 8"`, `BANK 8`, `LAYER pan`
- `PARAM iot:stage-lights/power 1`

Actions are queued to the engine, so a `GET` immediately after a `SET` may
still show the old value for a few milliseconds.

**Crestron / AMX:** open a TCP client to port 9100. Send commands, and parse the
lines you `SUBSCRIBE` to for feedback. Lines end with CR LF.

## 13.4 HTTP

All under the service API (default `http://127.0.0.1:5280`). Values may be passed in the query string
(`?value=0.5`) or as JSON (`{"value":0.5}`). Successful calls return `{"ok":true}`; rejected ones return
HTTP 400 with `{"ok":false,"error":"…"}`.

| Method & path | Parameters |
|---------------|------------|
| `POST /api/control/strips/{1-8}/fader` | `value` |
| `POST /api/control/strips/{n}/mute` (`solo`, `rec`, `select`) | `state` = on/off/toggle, or JSON `{"on":true}` |
| `POST /api/control/strips/{n}/encoder` | `value` (absolute) or `delta` (steps) |
| `POST /api/control/strips/{n}/encoder/push` | — |
| `POST /api/control/master/fader` | `value` |
| `POST /api/control/buttons/{name}` | `action` = press (default), down, up |
| `POST /api/control/bank` | `offset` or `delta` |
| `POST /api/control/layer/{id}` | — |
| `GET /api/control/state` | Full feedback snapshot |
| `GET /api/parameters?prefix=ch/01` | All known target values |
| `GET /api/parameters/{address}` | One value, e.g. `/api/parameters/iot:stage-lights/power` |
| `PUT` or `POST /api/parameters/{address}` | `value` (number, `on`/`off`) or `text` |
| `GET /api/events?meters=false&params=false` | **Server-Sent Events** stream: `surface` (feedback items), `status` (bank/layer/profile), `parameters` |

If `Api:Token` is set, send `Authorization: Bearer <token>`. HTTP is the only
interface with authentication; prefer it when controllers support it.

```bash
curl -X POST "http://192.168.1.20:5280/api/control/strips/3/fader?value=0.6" -H "Authorization: Bearer $TOKEN"
curl -X POST  http://192.168.1.20:5280/api/control/buttons/F7 -H "Authorization: Bearer $TOKEN"
curl -N      "http://192.168.1.20:5280/api/events" -H "Authorization: Bearer $TOKEN"
```

## 13.5 Implementation

| Piece | File |
|-------|------|
| Validation and mapping to engine inputs | `src/XTouch.Service/Control/ControlActions.cs` |
| Change detection shared by all protocols | `src/XTouch.Core/Feedback/SurfaceDiff.cs` |
| Parameter cache with change sequence numbers | `src/XTouch.Service/Control/ControlState.cs` |
| OSC server | `src/XTouch.Service/Control/OscControlServer.cs` |
| TCP server / text protocol | `TcpControlServer.cs`, `TextProtocolSession.cs` |
| HTTP control, parameters and SSE | `ControlEndpoints.cs` |
| Engine commands for absolute control | `SetStripButton`, `SetEncoderValue`, `SetTargetValue` in `src/XTouch.Core/Engine/EngineInputs.cs` |

Tests: `tests/XTouch.Integration.Tests/IpControlTests.cs` drives each interface
over real sockets against the full service. `TextProtocolTests.cs` covers the
command parser.
