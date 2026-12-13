using System.Diagnostics;

namespace XTouch.Targets.Daw;

/// <summary>Recognizes running DAWs by process name (case-insensitive, spaces ignored, '*' = any suffix).</summary>
public sealed class DawDetector
{
    private static readonly (string Name, string[] Patterns)[] BuiltIn =
    [
        ("SpeakUp", ["speakup"]),
        ("REAPER", ["reaper"]),
        ("Cubase", ["cubase*"]),
        ("Nuendo", ["nuendo*"]),
        ("Studio One", ["studioone*"]),
        ("Ableton Live", ["abletonlive*", "live"]),
        ("Bitwig Studio", ["bitwigstudio*", "bitwig*"]),
        ("Pro Tools", ["protools*"]),
        ("Logic Pro", ["logicpro*", "logic"]),
        ("FL Studio", ["fl64", "fl", "flstudio*"]),
        ("Cakewalk", ["cakewalk*"]),
        ("SONAR", ["sonar*"]),
        ("Ardour", ["ardour*"]),
        ("Harrison Mixbus", ["mixbus*"]),
        ("LUNA", ["luna"]),
        ("Reason", ["reason*"]),
        ("Samplitude", ["samplitude*"]),
        ("Sequoia", ["sequoia*"]),
        ("Waveform", ["waveform*"]),
        ("Digital Performer", ["digitalperformer*"]),
        ("Mixcraft", ["mixcraft*"]),
        ("GarageBand", ["garageband"]),
    ];

    private readonly (string Name, string[] Patterns)[] _known;
    private readonly Func<IEnumerable<string>> _processNames;

    public DawDetector(IEnumerable<string>? extra = null, Func<IEnumerable<string>>? processNames = null)
    {
        _processNames = processNames ?? RunningProcessNames;
        var custom = (extra ?? []).Select(Parse).Where(e => e is not null).Select(e => e!.Value);
        _known = [.. custom, .. BuiltIn];
    }

    /// <summary>Display names of the DAWs currently running, in a stable order.</summary>
    public IReadOnlyList<string> Detect()
    {
        IEnumerable<string> names;
        try { names = _processNames(); }
        catch (Exception) { return []; }
        var normalized = names.Select(Normalize).ToHashSet();
        return _known.Where(k => k.Patterns.Any(p => normalized.Any(n => Matches(n, p)))).Select(k => k.Name).Distinct().ToList();
    }

    public static bool Matches(string process, string pattern)
    {
        pattern = Normalize(pattern);
        return pattern.EndsWith('*') ? process.StartsWith(pattern[..^1], StringComparison.Ordinal) : process == pattern;
    }

    private static string Normalize(string s) => new string(s.Where(c => !char.IsWhiteSpace(c) && c != '-' && c != '_').ToArray()).ToLowerInvariant();

    private static (string, string[])? Parse(string entry)
    {
        int eq = entry.IndexOf('=');
        if (eq <= 0 || eq == entry.Length - 1) return null;
        return (entry[..eq].Trim(), entry[(eq + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    private static IEnumerable<string> RunningProcessNames()
    {
        var list = new List<string>();
        foreach (var p in Process.GetProcesses())
        {
            try { list.Add(p.ProcessName); }
            catch (InvalidOperationException) { }
            finally { p.Dispose(); }
        }
        return list;
    }
}
