using System.Globalization;
using XTouch.Abstractions;
using XTouch.Abstractions.Mcu;
using XTouch.Abstractions.Targets;
using XTouch.Core.Engine;

namespace XTouch.Service.Control;

public enum ButtonAction { Press, Down, Up }

/// <summary>
/// The one place where IP controller requests (REST, OSC, TCP) become engine inputs. Each method returns
/// null on success or an error message. Strip numbers are 1-based, like the labels on the X-Touch.
/// </summary>
public sealed class ControlActions(EngineChannel engine, ControlState state)
{
    public const int Strips = McuConstants.Strips;

    public string? Fader(int strip, double value)
    {
        if (CheckStrip(strip) is { } err) return err;
        if (!IsUnit(value)) return "fader value must be between 0 and 1";
        Post(new FromSurface(new FaderMoved(strip - 1, value)));
        return null;
    }

    public string? Master(double value)
    {
        if (!IsUnit(value)) return "fader value must be between 0 and 1";
        Post(new FromSurface(new FaderMoved(McuConstants.MasterFader, value)));
        return null;
    }

    public string? StripButton(int strip, StripButton kind, bool? on)
    {
        if (CheckStrip(strip) is { } err) return err;
        Post(new SetStripButton(strip - 1, kind, on));
        return null;
    }

    public string? EncoderValue(int strip, double value)
    {
        if (CheckStrip(strip) is { } err) return err;
        if (!IsUnit(value)) return "encoder value must be between 0 and 1";
        Post(new SetEncoderValue(strip - 1, value));
        return null;
    }

    public string? EncoderDelta(int strip, int delta)
    {
        if (CheckStrip(strip) is { } err) return err;
        if (delta == 0) return null;
        Post(new FromSurface(new EncoderTurned(strip - 1, Math.Clamp(delta, -63, 63))));
        return null;
    }

    public string? EncoderPush(int strip)
    {
        if (CheckStrip(strip) is { } err) return err;
        return PressNote(McuConstants.VPotPushBase + strip - 1, ButtonAction.Press);
    }

    public string? Button(string name, ButtonAction action)
    {
        if (!ButtonNames.TryGetNote(name, out int note)) return $"unknown button '{name}'";
        return PressNote(note, action);
    }

    public string? Bank(int offset)
    {
        if (offset < 0) return "bank offset must be >= 0";
        Post(new SetBankOffset(offset));
        return null;
    }

    public string? ShiftBank(int delta)
    {
        Post(new ShiftBank(delta));
        return null;
    }

    public string? Layer(string id)
    {
        var layers = state.Status.Layers;
        if (layers.Count > 0 && layers.All(l => !string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase)))
            return $"unknown layer '{id}' (layers: {string.Join(", ", layers.Select(l => l.Id))})";
        var match = layers.FirstOrDefault(l => string.Equals(l.Id, id, StringComparison.OrdinalIgnoreCase)).Id ?? id;
        Post(new SetLayer(match));
        return null;
    }

    /// <summary>Sets any target parameter. Address may be qualified, e.g. "iot:stage-lights/power".</summary>
    public string? SetParameter(string address, ParameterValue value)
    {
        address = address.Trim().TrimStart('/');
        if (address.Length == 0) return "address is required";
        Post(new SetTargetValue(address, value));
        return null;
    }

    public void SelfTest() => Post(new RunSelfTest());

    /// <summary>Parses "on/off/1/0/true/false/toggle" (null = toggle). Returns false if not recognized.</summary>
    public static bool TryParseSwitch(string? text, out bool? on)
    {
        on = null;
        switch (text?.Trim().ToLowerInvariant())
        {
            case null or "" or "toggle": return true;
            case "on" or "1" or "true" or "yes": on = true; return true;
            case "off" or "0" or "false" or "no": on = false; return true;
            default:
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) { on = d >= 0.5; return true; }
                return false;
        }
    }

    public static bool TryParseNumber(string? text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    private string? PressNote(int note, ButtonAction action)
    {
        if (action is ButtonAction.Press or ButtonAction.Down) Post(new FromSurface(new ButtonChanged(note, true)));
        if (action is ButtonAction.Press or ButtonAction.Up) Post(new FromSurface(new ButtonChanged(note, false)));
        return null;
    }

    private static string? CheckStrip(int strip) => strip is >= 1 and <= Strips ? null : $"strip must be 1..{Strips}";
    private static bool IsUnit(double v) => double.IsFinite(v) && v is >= 0 and <= 1;

    private void Post(EngineInput input)
    {
        if (!engine.Post(input)) throw new InvalidOperationException("Engine queue is closed");
    }
}
