using XTouch.Abstractions;
using XTouch.Abstractions.Mcu;
using static XTouch.Abstractions.Mcu.McuConstants;

namespace XTouch.Core.Feedback;

/// <summary>What changed on the surface, in protocol-neutral terms. Strip numbers are 1-based.</summary>
public enum FeedbackKind
{
    Fader,      // Strip, Number 0..1
    Master,     // Number 0..1
    Encoder,    // Strip, Number 0..1 (current layer's value)
    Mute,       // Strip, Number 0/1
    Solo,
    Rec,
    Select,
    Name,       // Strip, Text (top LCD line, trimmed)
    Value,      // Strip, Text (bottom LCD line, trimmed)
    Color,      // Strip, Text (Off, Red, ... White)
    Meter,      // Strip, Number 0..1 (12 MCU steps scaled)
    Button,     // Text = button name, Number 0/1 (LED lit)
    Display,    // Text = 7-segment display (12 chars)
}

public readonly record struct FeedbackItem(FeedbackKind Kind, int Strip, double Number, string? Text);

/// <summary>Computes the feedback items needed to go from one surface snapshot to the next. Pure; used by every IP control protocol.</summary>
public static class SurfaceDiff
{
    private const double FaderEpsilon = 1.0 / 4096;

    /// <param name="previous">Last snapshot the client has seen, or null for a full refresh.</param>
    public static List<FeedbackItem> Compute(SurfaceSnapshot? previous, SurfaceSnapshot next)
    {
        var items = new List<FeedbackItem>();
        bool full = previous is null;

        for (int s = 0; s < Strips; s++)
        {
            int n = s + 1;
            if (full || Math.Abs(previous!.Faders[s] - next.Faders[s]) > FaderEpsilon) items.Add(new(FeedbackKind.Fader, n, next.Faders[s], null));
            if (full || Math.Abs(previous!.EncoderValues[s] - next.EncoderValues[s]) > FaderEpsilon) items.Add(new(FeedbackKind.Encoder, n, next.EncoderValues[s], null));
            Led(FeedbackKind.Mute, MuteBase + s, n);
            Led(FeedbackKind.Solo, SoloBase + s, n);
            Led(FeedbackKind.Rec, RecBase + s, n);
            Led(FeedbackKind.Select, SelectBase + s, n);
            if (full || previous!.LcdTop[s] != next.LcdTop[s]) items.Add(new(FeedbackKind.Name, n, 0, next.LcdTop[s].Trim()));
            if (full || previous!.LcdBottom[s] != next.LcdBottom[s]) items.Add(new(FeedbackKind.Value, n, 0, next.LcdBottom[s].Trim()));
            if (full || previous!.LcdColors[s] != next.LcdColors[s]) items.Add(new(FeedbackKind.Color, n, (int)next.LcdColors[s], next.LcdColors[s].ToString()));
            if (full || previous!.Meters[s] != next.Meters[s]) items.Add(new(FeedbackKind.Meter, n, next.Meters[s] / (double)MeterMax, null));
        }

        if (full || Math.Abs(previous!.Faders[MasterFader] - next.Faders[MasterFader]) > FaderEpsilon)
            items.Add(new(FeedbackKind.Master, 0, next.Faders[MasterFader], null));

        for (int note = AssignTrack; note < FaderTouchBase; note++)
        {
            bool on = next.Leds[note] != LedState.Off;
            if (full ? on : previous!.Leds[note] != next.Leds[note])
                items.Add(new(FeedbackKind.Button, 0, on ? 1 : 0, ButtonNames.NameOf(note)));
        }

        if (full || previous!.Display != next.Display) items.Add(new(FeedbackKind.Display, 0, 0, next.Display));
        return items;

        void Led(FeedbackKind kind, int note, int strip)
        {
            bool on = next.Leds[note] != LedState.Off;
            if (full || (previous!.Leds[note] != LedState.Off) != on) items.Add(new(kind, strip, on ? 1 : 0, null));
        }
    }
}
