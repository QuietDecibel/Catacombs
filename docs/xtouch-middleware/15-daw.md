# 15. DAW mode: the middleware between the X-Touch and any DAW

In DAW mode the middleware sits between the X-Touch and your DAW. The DAW talks
Mackie Control to the middleware exactly as it would to an X-Touch, and the
middleware drives the real X-Touch:

```
X-Touch ⇄ USB MIDI ⇄ XTouch.Service ⇄ "XTM Surface" / "XTM Feedback" (virtual MIDI ports) ⇄ DAW (Mackie Control)
                           ⇅
     desktop app (Connections tab, live surface), IP controllers, IoT devices
```

Because the middleware owns the X-Touch, you also get:
- the live on-screen surface;
- IP controllers (OSC/TCP/HTTP) working against the DAW;
- buttons you reserve for IoT devices;
- automatic reconnects;
- a clear view of which DAW is connected.

## 15.1 One-time setup

**1. Create two virtual MIDI ports**

| OS | How |
|----|-----|
| Windows | Install [loopMIDI](https://www.tobias-erichsen.de/software/loopmidi.html) and add two ports named **`XTM Surface`** and **`XTM Feedback`**. Tick "start minimized with Windows". On Windows 11 with Windows MIDI Services you can instead create a loopback endpoint pair in the MIDI Settings app with those names. |
| macOS | Nothing to do: the service creates both ports when it starts (`CreateVirtualPorts`). The IAC Driver with two buses of those names also works. |

Don't put "X-Touch" in the port names. The service finds the real X-Touch by the name `X-TOUCH`.

**2. Point the DAW at the middleware, not the X-Touch**

Add a Mackie Control surface in the DAW and set its ports:
- **MIDI input** (what the DAW listens to) = `XTM Surface`
- **MIDI output** (what the DAW sends to) = `XTM Feedback`

Remove or disable any Mackie Control surface that uses the X-Touch's own port.

| DAW | Where |
|-----|-------|
| REAPER | Preferences → Control/OSC/web → Add → Mackie Control Universal |
| Cubase / Nuendo | Studio → Studio Setup → + → Mackie Control |
| Studio One | Options → External Devices → Add → Mackie → Control (Receive From = XTM Surface, Send To = XTM Feedback) |
| Ableton Live | Settings → Link, Tempo & MIDI → Control Surface: MackieControl |
| Logic Pro | Control Surfaces → Setup → New → Install → Mackie Control (Input Port = XTM Surface, Output Port = XTM Feedback) |
| Bitwig Studio | Settings → Controllers → Add → Mackie → Mackie Control |
| FL Studio | MIDI Settings: XTM Surface as input with type "Mackie Control Universal", and give XTM Feedback the same port number |
| Pro Tools | Uses HUI, which is not supported yet |

The same list is in the app under **Connections → How to point a DAW at the middleware**.

## 15.2 What happens when you open a DAW

1. The DAW opens `XTM Surface` / `XTM Feedback` and sends its first Mackie Control messages: a device query, track names, faders.
2. The service answers the handshake. Its **Connections** tab shows **Connected to REAPER**, or whichever DAW, recognized by its process name.
3. The surface **switches to the `daw-mcu` profile automatically** (`AutoSwitch`). From then on the X-Touch shows what the DAW sends, and its faders, buttons, encoders and jog wheel go to the DAW.
4. When the DAW closes, the link ends and the surface **returns to the profile you were using before**, e.g. the X32 mixer. If you picked another profile by hand in the meantime, it is left alone.

The switch is not saved: after a restart the service starts on your normal
profile and switches again when a DAW connects.

**Which DAW is connected** shows in three places:
- the header, e.g. `DAW: REAPER (Mackie Control)` and `DAW mode · REAPER`;
- the **Connections** tab, with ports, handshake, last message time and setup hints;
- `GET /api/connections` and `GET /api/daw`.

If a known DAW is running but hasn't talked to the middleware, the Connections
tab says so and tells you what to set. If the X-Touch port is held by another
program, the X-Touch row shows "port in use"; that usually means the DAW
was pointed at the X-Touch directly.

## 15.3 Keeping some buttons for yourself

In DAW mode every control belongs to the DAW, except buttons listed in the
`daw-mcu` profile's `buttons`. For example, to keep F8 for the house lights,
edit `daw-mcu` in the Profiles tab:

```json
{
  "id": "daw-mcu", "name": "DAW (Mackie Control)", "target": "daw", "mode": "Passthrough",
  "buttons": {
    "F8": { "target": "iot", "address": "house-lights/power", "converter": "toggle", "mode": "Toggle" }
  }
}
```

Those buttons never reach the DAW, and their LEDs show the device state.

## 15.4 Settings (`Targets:Daw`)

| Setting | Default | Meaning |
|---------|---------|---------|
| `Enabled` | `true` | DAW support on/off |
| `ToDawPort` / `FromDawPort` | `XTM Surface` / `XTM Feedback` | The two virtual ports |
| `CreateVirtualPorts` | `true` | Create the ports automatically where possible (macOS) |
| `AutoSwitch` | `true` | Switch to `Profile` when a DAW connects and back when it closes |
| `Profile` | `daw-mcu` | The DAW-mode profile |
| `IdleTimeout` | `00:10:00` | For DAWs not recognized by process name: link ends after this much silence |
| `KnownDaws` | — | Extra DAWs to recognize, e.g. `"My DAW=mydaw*"` |
| `Simulator` | `false` | Built-in simulated DAW for trying DAW mode without one |

Try it without a DAW:

```bash
DOTNET_ENVIRONMENT=Demo dotnet run --project src/XTouch.Service -- --Targets:Daw:Simulator=true
```

The surface switches to DAW mode with 24 tracks named "Trk 1"… In this mode:
- banks, mute, solo and select work;
- PLAY starts a running timecode and meters.

## 15.5 How it works

| Piece | File |
|-------|------|
| DAW side of Mackie Control: decode feedback, encode input, handshake | `src/XTouch.Surface/Mcu/McuHostCodec.cs` |
| The `daw` target: ports, link state, image replay, meter decay | `src/XTouch.Targets.Daw/DawAdapter.cs` |
| DAW recognition by process name | `DawDetector.cs` |
| Simulated DAW | `DawSimulator.cs` |
| Passthrough mode in the engine | `ControlEngine.cs` (`OnSurfacePassthrough`, `ApplyFeedback`) |
| Automatic profile switching | `src/XTouch.Service/Workers/DawProfileSwitcher.cs` |

Notes:
- **Feedback image.** The adapter keeps an image of everything the DAW last
  sent, so switching into DAW mode (or reconnecting the X-Touch) repaints the
  surface immediately, without waiting for the DAW to resend.
- **Meters.** These fall when the DAW stops sending, as on real hardware.
- **Fader touch.** The touch rule still applies: a DAW echo never moves a fader under your hand.

## 15.6 Limitations

- Main unit only. X-Touch Extender (second set of 8 strips) and HUI (Pro Tools) are not supported yet.
- Only one DAW at a time; the DAWs share the same pair of ports.
- DAW recognition by process name covers the common DAWs. Others still work and show "a DAW"; add them with `KnownDaws` for a name.
- Not yet tested against real DAWs. The protocol is exercised against the built-in simulator and unit tests. Check each DAW you use with the MIDI trace on the Diagnostics tab.
