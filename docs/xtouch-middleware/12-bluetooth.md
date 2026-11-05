# 12. Bluetooth: options and how to add it

**Short answer:** none of the Bluetooth setups below need code changes today:

- **Wireless X-Touch:** a Bluetooth MIDI adapter or dongle, with the service selecting that MIDI port.
- **Bluetooth lights and plugs:** bridged through Home Assistant and its existing IoT preset.

Native Bluetooth support inside the service is possible and sketched in §12.4, but it can only be built and tested on Windows or macOS with real Bluetooth hardware.

> Research status (November 2026). The X-Touch has **no built-in Bluetooth**. Behringer
> documents USB, 5-pin MIDI and Ethernet only. Product claims below come from
> manufacturer and retailer pages; verify on your own hardware before a show.

## 12.1 What "Bluetooth" can mean for this system

| Goal | Recommended route | Code changes |
|------|-------------------|--------------|
| X-Touch without a cable to the PC | BLE MIDI adapter on the X-Touch + BLE MIDI on the PC (§12.2) | None |
| Control Bluetooth lights, plugs and sensors | Pair them with Home Assistant, use the `home-assistant` IoT preset ([doc 14](14-iot.md)) | None |
| Tablet or phone as a remote | Use OSC or the HTTP API over Wi-Fi ([doc 13](13-ip-control.md)). Bluetooth adds nothing here | None |
| Native BLE devices inside the service | New `ble` IoT driver (§12.4) | New code (Windows/Linux) |
| Native BLE MIDI without OS support | New `BleMidi` surface transport (§12.4) | New code (Windows) |

## 12.2 Wireless X-Touch via Bluetooth MIDI (no code)

The service already uses whatever MIDI port the operating system offers
(`Surface:InputPortName` / `OutputPortName`). Once a Bluetooth MIDI link shows
up as a MIDI port, it works like the USB cable.

**Surface side: put Bluetooth on the X-Touch**

| Adapter | How it connects | Notes |
|---------|-----------------|-------|
| CME **WIDI Master** | Plugs into the X-Touch's 5-pin **MIDI IN and OUT** | Powered by the MIDI port, no battery. Set the X-Touch to MC mode with the **MIDI** (DIN) interface instead of USB. |
| CME **WIDI Jack** / Nektar **WIDIFLEX** | 5-pin DIN cable or plug with built-in Bluetooth | Same as above. |
| CME **WIDI Uhost** | USB host for class-compliant USB MIDI devices | Plug the X-Touch's USB into it. The X-Touch is class-compliant, so this *should* work but is unverified. Keeps the USB interface setting. |

**PC side: receive Bluetooth MIDI**

| PC | How | Notes |
|----|-----|-------|
| **macOS** | Audio MIDI Setup → MIDI Studio → Bluetooth → Connect | Appears as a normal CoreMIDI port. Works with the existing DryWetMIDI transport. |
| **Windows (simplest)** | A second WIDI device as a USB dongle (e.g. **WIDI Bud Pro**) | Pairs with the adapter on the X-Touch and appears to Windows as a plain USB MIDI port. No drivers, nothing to change in the service. |
| **Windows (no dongle)** | **Windows MIDI Services** Bluetooth MIDI transport | In preview. Microsoft's GitHub says the in-box release is expected in the last week of November 2026 for Windows 11 25H2 and later. Older apps see these ports through its compatibility layer; verify with the service's port list in the UI's Settings tab. |
| **Windows (older option)** | KORG BLE-MIDI driver | Some WIDI listings say they work on Windows through this driver. |

**Bandwidth.** Bluetooth MIDI and DIN MIDI carry about as much data as each
other, far less than USB. The renderer already coalesces and diffs feedback.
For a Bluetooth link, slow it down a little in `appsettings.Local.json`:

```json
{ "Surface": { "RenderInterval": "00:00:00.020", "MeterInterval": "00:00:00.150" } }
```

Bank changes repaint two LCD lines (about 130 bytes of SysEx) plus faders and
LEDs, so expect about 100 ms for a full repaint over Bluetooth instead of a few
milliseconds.

## 12.3 Bluetooth IoT devices (no code)

Most Bluetooth bulbs and plugs use vendor-specific protocols. The robust route is:

1. Add them to **Home Assistant**, using its Bluetooth integration or an ESPHome
   Bluetooth proxy near the stage.
2. Add each one to the service as a `home-assistant` IoT device using its
   entity id ([doc 14](14-iot.md#home-assistant)).

The service then switches and dims them like any other device, from the
X-Touch, OSC, TCP, HTTP or the Devices tab.

## 12.4 Adding native Bluetooth to the service

Only worth doing if the no-code routes above don't fit. Both designs plug into
existing extension points, so nothing else in the service changes.

### A. `ble` IoT driver (Bluetooth Low Energy GATT devices)

- **Library:** [`InTheHand.BluetoothLE`](https://www.nuget.org/packages/InTheHand.BluetoothLE) (32feet.NET).
  - Builds for **Windows** (`net8.0-windows10.0.19041`+), **Linux** (generic target via BlueZ/`Linux.Bluetooth`), Android, iOS and Mac Catalyst.
  - Plain macOS support isn't listed explicitly.
- **Where:** a third driver in `XTouch.Targets.Iot` next to `Http` and `Mqtt`.
- **Config sketch:**
  ```json
  { "Id": "uplight", "Driver": "Ble", "Address": "C4:7C:8D:12:34:56",
    "Parameters": [
      { "Key": "power", "Kind": "Toggle", "Service": "0000ffe5-0000-1000-8000-00805f9b34fb",
        "Characteristic": "0000ffe9-0000-1000-8000-00805f9b34fb",
        "OnBytes": "CC2333", "OffBytes": "CC2433" } ] }
  ```
  The bytes above are an example; every vendor's protocol differs and often has
  to be reverse-engineered.
- **Runtime:**
  1. Connect with `BluetoothDevice.FromIdAsync`.
  2. Get the GATT service and characteristic.
  3. Write bytes to set values; subscribe to notifications to read state.
  4. Reconnect on drop, like the MQTT loop does.
- **Build:** Windows needs a Windows-specific target framework for this project
  (`net10.0-windows10.0.19041.0`), or a separate `XTouch.Targets.Iot.Ble` project
  that only the Windows build references.

### B. `BleMidi` surface transport (X-Touch via a BLE MIDI adapter, no OS support)

- **Where:** a new `IMidiTransport` in `XTouch.Surface/Transport`, selected with
  `Surface:Transport=BleMidi`.
- **Protocol:** the MIDI Association's BLE-MIDI spec.
  - Service `03B80E5A-EDE8-4B33-A751-6CE34EC4C700`.
  - Data I/O characteristic `7772E5DB-3868-4112-A1A9-F2669D106BF3`, which supports write-without-response and notify.
- **Framing:**
  - Each packet starts with a header byte: bit 7 set, followed by the high 6 bits of a 13-bit millisecond timestamp.
  - Each MIDI message is preceded by a timestamp byte: bit 7 set, followed by the low 7 bits.
  - Running status is allowed.
  - SysEx (the LCD text) can span several packets of at most MTU − 3 bytes.
- **Work:**
  1. Encode the decoder's input and the renderer's output into that framing, and decode the reverse.
  2. Scan and connect: Windows `Windows.Devices.Bluetooth`, or `InTheHand.BluetoothLE`.
  3. Raise `ConnectionChanged` on drop and reconnect.
  4. Unit-test the framing against byte tables in the spec, like the MCU codec tests.
- **Advice:** once Windows MIDI Services ships its Bluetooth transport, this
  driver becomes unnecessary on Windows 11. Prefer the OS route (§12.2) unless
  you must support older Windows.

### What a native implementation needs

- A Windows or macOS machine with Bluetooth. This cloud environment has no
  Bluetooth radio, so the code could be written but not tested here.
- The exact devices, for BLE IoT the vendor and model, because their GATT
  protocols differ.

## Sources

- Windows MIDI Services Bluetooth MIDI preview and in-box timing: <https://github.com/microsoft/MIDI/releases/tag/inbox-dev-preview-7>, <https://midi.org/midi-2-0-coming-to-windows-11>
- InTheHand.BluetoothLE platforms: <https://www.nuget.org/packages/InTheHand.BluetoothLE>
- CME WIDI adapters: <https://www.cme-pro.com/widi-premium-bluetooth-midi/>, <https://ask.audio/articles/cme-intros-widi-master-wireless-midi-over-bluetooth-adaptor>
