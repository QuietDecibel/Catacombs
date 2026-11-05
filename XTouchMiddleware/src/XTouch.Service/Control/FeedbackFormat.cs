using System.Globalization;
using XTouch.Abstractions.Targets;
using XTouch.Core.Feedback;

namespace XTouch.Service.Control;

/// <summary>Shared formatting for the text protocol and OSC.</summary>
public static class FeedbackFormat
{
    public static string Number(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    public static string Quote(string? text) => "\"" + (text ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    public static string Value(ParameterValue v) => v.Text is not null ? Quote(v.Text) : Number(v.Number);

    public static string OnOff(double v) => v >= 0.5 ? "ON" : "OFF";

    /// <summary>One text-protocol line per feedback item, e.g. "FADER 3 0.75", "MUTE 3 ON", "NAME 3 \"Kick\"".</summary>
    public static string ToLine(FeedbackItem i) => i.Kind switch
    {
        FeedbackKind.Fader => $"FADER {i.Strip} {Number(i.Number)}",
        FeedbackKind.Master => $"MASTER {Number(i.Number)}",
        FeedbackKind.Encoder => $"ENCODER {i.Strip} {Number(i.Number)}",
        FeedbackKind.Mute => $"MUTE {i.Strip} {OnOff(i.Number)}",
        FeedbackKind.Solo => $"SOLO {i.Strip} {OnOff(i.Number)}",
        FeedbackKind.Rec => $"REC {i.Strip} {OnOff(i.Number)}",
        FeedbackKind.Select => $"SELECT {i.Strip} {OnOff(i.Number)}",
        FeedbackKind.Name => $"NAME {i.Strip} {Quote(i.Text)}",
        FeedbackKind.Value => $"VALUE {i.Strip} {Quote(i.Text)}",
        FeedbackKind.Color => $"COLOR {i.Strip} {i.Text}",
        FeedbackKind.Meter => $"METER {i.Strip} {Number(i.Number)}",
        FeedbackKind.Button => $"BUTTON {i.Text} {OnOff(i.Number)}",
        FeedbackKind.Display => $"DISPLAY {Quote(i.Text)}",
        _ => "",
    };

    /// <summary>OSC address and argument for a feedback item, e.g. ("/xtouch/strip/3/fader", 0.75f).</summary>
    public static (string Address, object Arg) ToOsc(FeedbackItem i, string prefix) => i.Kind switch
    {
        FeedbackKind.Fader => ($"{prefix}/strip/{i.Strip}/fader", (float)i.Number),
        FeedbackKind.Master => ($"{prefix}/master/fader", (float)i.Number),
        FeedbackKind.Encoder => ($"{prefix}/strip/{i.Strip}/encoder", (float)i.Number),
        FeedbackKind.Mute => ($"{prefix}/strip/{i.Strip}/mute", (int)i.Number),
        FeedbackKind.Solo => ($"{prefix}/strip/{i.Strip}/solo", (int)i.Number),
        FeedbackKind.Rec => ($"{prefix}/strip/{i.Strip}/rec", (int)i.Number),
        FeedbackKind.Select => ($"{prefix}/strip/{i.Strip}/select", (int)i.Number),
        FeedbackKind.Name => ($"{prefix}/strip/{i.Strip}/name", i.Text ?? ""),
        FeedbackKind.Value => ($"{prefix}/strip/{i.Strip}/value", i.Text ?? ""),
        FeedbackKind.Color => ($"{prefix}/strip/{i.Strip}/color", i.Text ?? ""),
        FeedbackKind.Meter => ($"{prefix}/strip/{i.Strip}/meter", (float)i.Number),
        FeedbackKind.Button => ($"{prefix}/button/{i.Text}", (int)i.Number),
        _ => ($"{prefix}/display", i.Text ?? ""),
    };
}
