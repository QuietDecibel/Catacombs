using System.Text;
using XTouch.Abstractions;
using XTouch.Abstractions.Targets;
using XTouch.Core.Engine;
using XTouch.Core.Feedback;

namespace XTouch.Service.Control;

/// <summary>
/// One client of the line-based text protocol (used over TCP). Commands are case-insensitive words separated by
/// spaces; text with spaces goes in double quotes. Actions answer "OK" or "ERR &lt;reason&gt;"; queries answer with the
/// value line. Socket-free so it can be tested directly. See docs/xtouch-middleware/13-ip-control.md.
/// </summary>
public sealed class TextProtocolSession(ControlActions actions, ControlState state, string? token)
{
    public const string Help =
        "COMMANDS: FADER <1-8|MASTER> <0-1> | MUTE|SOLO|REC|SELECT <1-8> [ON|OFF|TOGGLE] | ENCODER <1-8> <0-1|+n|-n> | PUSH <1-8> | " +
        "PRESS <button> | BUTTON <button> DOWN|UP | BANK <offset|+n|-n> | LAYER <id> | SET <address> <value> | GET <address|FADER n|MUTE n|...|BANK|LAYER|STATUS> | " +
        "SURFACE | STATUS | SUBSCRIBE [SURFACE] [PARAMS] [METERS] | UNSUBSCRIBE | PING | AUTH <token> | QUIT";

    private bool _authenticated = string.IsNullOrEmpty(token);
    private SurfaceSnapshot? _lastSurface;
    private int _lastBank = -1;
    private string? _lastLayer;
    private long _paramSeq;

    public bool SubscribedSurface { get; private set; }
    public bool SubscribedParams { get; private set; }
    public bool SubscribedMeters { get; private set; }
    public bool Closed { get; private set; }

    public IReadOnlyList<string> Execute(string line)
    {
        var t = Tokenize(line);
        if (t.Count == 0) return [];
        var cmd = t[0].ToUpperInvariant();

        if (!_authenticated)
        {
            if (cmd == "AUTH" && t.Count > 1 && t[1] == token) { _authenticated = true; return ["OK"]; }
            if (cmd == "QUIT") { Closed = true; return ["BYE"]; }
            return ["ERR authentication required (AUTH <token>)"];
        }

        try
        {
            return cmd switch
            {
                "PING" => ["PONG"],
                "HELP" => [Help],
                "AUTH" => ["OK"],
                "QUIT" or "EXIT" or "BYE" => Quit(),
                "STATUS" => [StatusLine()],
                "FADER" => Fader(t),
                "MASTER" => Result(t.Count > 1 && ControlActions.TryParseNumber(t[1], out var mv) ? actions.Master(mv) : "usage: MASTER <0-1>"),
                "MUTE" => StripButton(t, Core.Engine.StripButton.Mute),
                "SOLO" => StripButton(t, Core.Engine.StripButton.Solo),
                "REC" => StripButton(t, Core.Engine.StripButton.Rec),
                "SELECT" => StripButton(t, Core.Engine.StripButton.Select),
                "ENCODER" => Encoder(t),
                "PUSH" => Result(t.Count > 1 && int.TryParse(t[1], out var ps) ? actions.EncoderPush(ps) : "usage: PUSH <1-8>"),
                "PRESS" => Result(t.Count > 1 ? actions.Button(t[1], ButtonAction.Press) : "usage: PRESS <button>"),
                "BUTTON" => Button(t),
                "BANK" => Bank(t),
                "LAYER" => Result(t.Count > 1 ? actions.Layer(t[1]) : "usage: LAYER <id>"),
                "SET" => Set(t),
                "GET" => Get(t),
                "SURFACE" => [.. SurfaceDiff.Compute(null, state.Surface).Select(FeedbackFormat.ToLine), $"BANK {state.Status.BankOffset}", $"LAYER {state.Status.Layer}", "OK"],
                "SUBSCRIBE" => Subscribe(t),
                "UNSUBSCRIBE" => Unsubscribe(),
                _ => [$"ERR unknown command '{t[0]}' (HELP lists commands)"],
            };
        }
        catch (Exception ex)
        {
            return [$"ERR {ex.Message}"];
        }
    }

    /// <summary>Feedback lines since the last call (only for subscribed categories).</summary>
    public List<string> PollFeedback()
    {
        var lines = new List<string>();
        if (SubscribedSurface)
        {
            var surface = state.Surface;
            if (!ReferenceEquals(surface, _lastSurface))
            {
                foreach (var item in SurfaceDiff.Compute(_lastSurface, surface))
                    if (item.Kind != FeedbackKind.Meter || SubscribedMeters) lines.Add(FeedbackFormat.ToLine(item));
                _lastSurface = surface;
            }
            var status = state.Status;
            if (status.BankOffset != _lastBank) { _lastBank = status.BankOffset; lines.Add($"BANK {status.BankOffset}"); }
            if (status.Layer != _lastLayer) { _lastLayer = status.Layer; lines.Add($"LAYER {status.Layer}"); }
        }
        if (SubscribedParams)
        {
            foreach (var (k, v) in state.ChangedSince(_paramSeq, out _paramSeq))
                lines.Add($"PARAM {k} {FeedbackFormat.Value(v)}");
        }
        return lines;
    }

    private string[] Quit()
    {
        Closed = true;
        return ["BYE"];
    }

    private string StatusLine()
    {
        var s = state.Status;
        var targets = string.Join(",", s.Targets.Select(t => $"{t.Key}:{(t.Value ? "on" : "off")}"));
        return $"STATUS surface={(s.SurfaceConnected ? "on" : "off")} targets={targets} profile={s.ProfileId} bank={s.BankOffset} channels={s.ChannelCount} layer={s.Layer}";
    }

    private string[] Fader(List<string> t)
    {
        if (t.Count < 3 || !ControlActions.TryParseNumber(t[2], out var v)) return ["ERR usage: FADER <1-8|MASTER> <0-1>"];
        if (t[1].Equals("MASTER", StringComparison.OrdinalIgnoreCase)) return Result(actions.Master(v));
        return int.TryParse(t[1], out var strip) ? Result(actions.Fader(strip, v)) : ["ERR usage: FADER <1-8|MASTER> <0-1>"];
    }

    private string[] StripButton(List<string> t, StripButton kind)
    {
        if (t.Count < 2 || !int.TryParse(t[1], out var strip)) return [$"ERR usage: {kind.ToString().ToUpperInvariant()} <1-8> [ON|OFF|TOGGLE]"];
        if (!ControlActions.TryParseSwitch(t.Count > 2 ? t[2] : null, out var on)) return ["ERR state must be ON, OFF or TOGGLE"];
        return Result(actions.StripButton(strip, kind, on));
    }

    private string[] Encoder(List<string> t)
    {
        if (t.Count < 3 || !int.TryParse(t[1], out var strip)) return ["ERR usage: ENCODER <1-8> <0-1|+n|-n>"];
        if (t[2].StartsWith('+') || t[2].StartsWith('-'))
            return int.TryParse(t[2], out var delta) ? Result(actions.EncoderDelta(strip, delta)) : ["ERR relative steps must be whole numbers, e.g. +3"];
        return ControlActions.TryParseNumber(t[2], out var v) ? Result(actions.EncoderValue(strip, v)) : ["ERR usage: ENCODER <1-8> <0-1|+n|-n>"];
    }

    private string[] Button(List<string> t)
    {
        if (t.Count < 2) return ["ERR usage: BUTTON <button> [DOWN|UP|PRESS]"];
        var action = (t.Count > 2 ? t[2].ToUpperInvariant() : "PRESS") switch
        {
            "DOWN" or "ON" or "1" => ButtonAction.Down,
            "UP" or "OFF" or "0" => ButtonAction.Up,
            _ => ButtonAction.Press,
        };
        return Result(actions.Button(t[1], action));
    }

    private string[] Bank(List<string> t)
    {
        if (t.Count < 2) return [$"BANK {state.Status.BankOffset}"];
        if (!int.TryParse(t[1], out var n)) return ["ERR usage: BANK <offset|+n|-n>"];
        return Result(t[1].StartsWith('+') || t[1].StartsWith('-') ? actions.ShiftBank(n) : actions.Bank(n));
    }

    private string[] Set(List<string> t)
    {
        if (t.Count < 3) return ["ERR usage: SET <address> <value>"];
        var raw = t[2];
        ParameterValue value =
            ControlActions.TryParseNumber(raw, out var d) ? new(d)
            : raw.ToUpperInvariant() is "ON" or "TRUE" ? new(1)
            : raw.ToUpperInvariant() is "OFF" or "FALSE" ? new(0)
            : ParameterValue.OfText(raw);
        return Result(actions.SetParameter(t[1], value));
    }

    private string[] Get(List<string> t)
    {
        if (t.Count < 2) return ["ERR usage: GET <address|FADER n|...>"];
        var what = t[1].ToUpperInvariant();
        switch (what)
        {
            case "BANK": return [$"BANK {state.Status.BankOffset}"];
            case "LAYER": return [$"LAYER {state.Status.Layer}"];
            case "STATUS": return [StatusLine()];
            case "MASTER": return [FeedbackFormat.ToLine(Find(FeedbackKind.Master, 0, null))];
            case "DISPLAY": return [FeedbackFormat.ToLine(Find(FeedbackKind.Display, 0, null))];
            case "BUTTON" when t.Count > 2:
                return [SurfaceDiff.Compute(null, state.Surface).FirstOrDefault(i => i.Kind == FeedbackKind.Button && string.Equals(i.Text, t[2], StringComparison.OrdinalIgnoreCase)) is { Text: not null } b
                    ? FeedbackFormat.ToLine(b) : $"BUTTON {t[2].ToUpperInvariant()} OFF"];
        }
        if (Enum.TryParse<FeedbackKind>(what, ignoreCase: true, out var kind) && kind is not (FeedbackKind.Button or FeedbackKind.Display or FeedbackKind.Master))
        {
            if (t.Count < 3 || !int.TryParse(t[2], out var strip) || strip is < 1 or > ControlActions.Strips) return [$"ERR usage: GET {what} <1-8>"];
            return [FeedbackFormat.ToLine(Find(kind, strip, null))];
        }
        var address = t[1].TrimStart('/');
        return state.TryGetParameter(address, out var v) ? [$"PARAM {address} {FeedbackFormat.Value(v)}"] : [$"ERR no value known for '{address}'"];
    }

    private FeedbackItem Find(FeedbackKind kind, int strip, string? text) =>
        SurfaceDiff.Compute(null, state.Surface).First(i => i.Kind == kind && i.Strip == strip && (text is null || i.Text == text));

    private string[] Subscribe(List<string> t)
    {
        var parts = t.Skip(1).Select(x => x.ToUpperInvariant()).ToHashSet();
        if (parts.Count == 0 || parts.Contains("SURFACE") || parts.Contains("ALL")) { SubscribedSurface = true; _lastSurface = null; _lastBank = -1; _lastLayer = null; }
        if (parts.Contains("PARAMS") || parts.Contains("ALL")) { SubscribedParams = true; _paramSeq = 0; }
        if (parts.Contains("METERS") || parts.Contains("ALL")) SubscribedMeters = true;
        return ["OK"];
    }

    private string[] Unsubscribe()
    {
        SubscribedSurface = SubscribedParams = SubscribedMeters = false;
        return ["OK"];
    }

    private static string[] Result(string? error) => [error is null ? "OK" : $"ERR {error}"];

    /// <summary>Splits on spaces; double quotes group words; backslash escapes inside quotes.</summary>
    public static List<string> Tokenize(string line)
    {
        var tokens = new List<string>();
        var sb = new StringBuilder();
        bool inQuotes = false, hasToken = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQuotes)
            {
                if (c == '\\' && i + 1 < line.Length) sb.Append(line[++i]);
                else if (c == '"') inQuotes = false;
                else sb.Append(c);
            }
            else if (c == '"') { inQuotes = true; hasToken = true; }
            else if (char.IsWhiteSpace(c))
            {
                if (hasToken) { tokens.Add(sb.ToString()); sb.Clear(); hasToken = false; }
            }
            else { sb.Append(c); hasToken = true; }
        }
        if (hasToken) tokens.Add(sb.ToString());
        return tokens;
    }
}
