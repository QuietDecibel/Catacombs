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

## 15.1 Two ways to connect a DAW

| Connection | What the DAW sees | Use it when |
|------------|-------------------|-------------|
| **Ports** (default) | Two MIDI ports, `XTM Surface` and `XTM Feedback` | Most DAWs (REAPER, Cubase, Live, …). |
| **Device** (Windows MIDI Services) | One MIDI device named **`X-Touch Middleware`**, created by the service while it runs | Your DAW uses the Windows MIDI Services SDK, or you want a single named device and no loopMIDI. |

**Device** needs Windows 11 with Windows MIDI Services and the middleware's Windows plug-in (§15.7). The ports
can also be created without loopMIDI when the plug-in is installed: the service then creates `XTM Surface` and
`XTM Feedback` itself as Windows MIDI Services loopbacks.

## 15.1a One-time setup for Ports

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
| SpeakUp | Settings → Control surface → tick "Connect to a control surface" (ports XTM Surface / XTM Feedback) → Apply |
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

## 15.6 The "X-Touch Middleware" MIDI device (Windows MIDI Services)

With **Device**, the service hosts its own MIDI device through Windows MIDI Services:
- **Name:** `X-Touch Middleware` (`Targets:Daw:DeviceName`).
- **Lifetime:** exists only while the service runs.
- **Visibility:** apps using the Windows MIDI Services SDK see it as a UMP endpoint. Older WinMM / WinRT MIDI 1.0 apps can use it as a MIDI 1.0 port.

**What your DAW does:**
1. Open the endpoint named `X-Touch Middleware`. The middleware notices the moment the DAW opens it, so the Connections tab shows the DAW as connected before any MIDI flows.
2. Send and receive **Mackie Control** on **group 1** as MIDI 1.0 messages. The tables are in [doc 03](03-xtouch-protocol-reference.md):
   - **Input** (from the X-Touch): faders are pitch bend, buttons are note-on, encoders are relative CCs.
   - **Feedback** (to the X-Touch): faders, LEDs, LCD SysEx, meters, rings.
3. MIDI 2.0 channel-voice messages are also accepted and converted to MIDI 1.0. SysEx uses the standard 7-bit SysEx packets.

When the DAW closes the endpoint, the link ends and the surface switches back to your previous profile.

## 15.7 Installing the Windows MIDI Services plug-in

The plug-in (`XTouch.Daw.WindowsMidiServices.dll`) is built by the install script when it finds the SDK package
`Windows.Devices.Midi2`:
- **In your NuGet cache:** any app built with the SDK, including your own DAW, has already put it there.
- **Or in `XTouchMiddleware\packages\`:** download `Windows.Devices.Midi2.<version>.nupkg` from the Windows MIDI Services releases (<https://aka.ms/midireleases>) into this folder.

Then:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\Install-DesktopShortcut.ps1 -DawConnection Device
```

`-DawConnection Device` sets `Targets:Daw:Transport` to `WindowsMidiServices` in the service's
`appsettings.Local.json`, and `-DawConnection Ports` sets it back. Pick a specific SDK version with
`-MidiSdkVersion 0.99.98-preview.14`.

If the device can't be created, the Connections tab says why. Typical causes:
- Windows MIDI Services isn't running.
- The PC is set to the legacy MIDI mode.
- The plug-in is missing.

## 15.8 Limitations

- Main unit only. X-Touch Extender (second set of 8 strips) and HUI (Pro Tools) are not supported yet.
- Only one DAW at a time; the DAWs share the same pair of ports.
- DAW recognition by process name covers the common DAWs. Others still work and show "a DAW"; add them with `KnownDaws` for a name.
- The Windows MIDI Services device has not been run on Windows yet.
  - It was checked against the SDK's published API definitions.
  - Its UMP conversion is unit-tested.
  - Try it with your DAW and the MIDI trace before relying on it.
- Not yet tested against real DAWs. The protocol is exercised against the built-in simulator and unit tests. Check each DAW you use with the MIDI trace on the Diagnostics tab.
