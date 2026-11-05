using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace XTouch.Targets.Iot;

/// <summary>Value scaling, state parsing and template expansion for IoT parameters. Pure functions.</summary>
public static partial class IotValues
{
    [GeneratedRegex(@"\{(?<name>[A-Za-z0-9_]+)\}")]
    private static partial Regex Placeholder();

    /// <summary>Engine value (0..1) → device units (Min..Max).</summary>
    public static double ToDevice(IotParameterOptions p, double normalized) =>
        p.Min + Math.Clamp(normalized, 0, 1) * (p.Max - p.Min);

    /// <summary>Device units → engine value (0..1).</summary>
    public static double ToNormalized(IotParameterOptions p, double device) =>
        p.Max == p.Min ? 0 : Math.Clamp((device - p.Min) / (p.Max - p.Min), 0, 1);

    /// <summary>Formats a device value: whole numbers when the range is whole (e.g. 0..255), otherwise up to 4 decimals.</summary>
    public static string FormatDevice(IotParameterOptions p, double device) =>
        IsWhole(p.Min) && IsWhole(p.Max) && Math.Abs(p.Max - p.Min) >= 2
            ? Math.Round(device).ToString(CultureInfo.InvariantCulture)
            : device.ToString("0.####", CultureInfo.InvariantCulture);

    private static bool IsWhole(double v) => Math.Abs(v - Math.Round(v)) < 1e-9;

    /// <summary>Replaces {value}, {normalized}, {percent}, {byte}, {bool}, {onoff}, {ONOFF}, {text} and device vars.</summary>
    public static string Expand(string template, IReadOnlyDictionary<string, string> vars, IotParameterOptions? p = null, double? normalized = null, string? text = null) =>
        Placeholder().Replace(template, m =>
        {
            var name = m.Groups["name"].Value;
            if (normalized is { } n && p is not null)
            {
                bool on = n >= 0.5;
                switch (name)
                {
                    case "value": return p.Kind == IotParameterKind.Toggle ? (on ? "1" : "0") : FormatDevice(p, ToDevice(p, n));
                    case "normalized": return n.ToString("0.####", CultureInfo.InvariantCulture);
                    case "percent": return Math.Round(n * 100).ToString(CultureInfo.InvariantCulture);
                    case "byte": return Math.Round(n * 255).ToString(CultureInfo.InvariantCulture);
                    case "bool": return on ? "true" : "false";
                    case "onoff": return on ? "on" : "off";
                    case "ONOFF": return on ? "ON" : "OFF";
                }
            }
            if (name == "text" && text is not null) return text;
            return vars.TryGetValue(name, out var v) ? v : m.Value;
        });

    /// <summary>
    /// Reads a state payload (JSON or plain text) into an engine value. Returns null when the payload does not
    /// contain the value (e.g. a Tasmota RESULT message about something else).
    /// </summary>
    public static double? ParseState(IotParameterOptions p, string payload)
    {
        string? raw = payload.Trim();
        if (!string.IsNullOrEmpty(p.StatePath))
        {
            raw = ReadJsonPath(payload, p.StatePath, out bool found);
            if (!found) return null;
            if (raw is null) return p.Kind == IotParameterKind.Toggle ? 0 : 0; // JSON null, e.g. brightness of a light that is off
        }
        else if (raw.StartsWith('"') && raw.EndsWith('"') && raw.Length >= 2)
        {
            raw = raw[1..^1];
        }

        if (p.Kind == IotParameterKind.Toggle)
        {
            if (p.OnState is { } onState) return string.Equals(raw, onState, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            return raw.ToLowerInvariant() switch
            {
                "on" or "true" or "1" or "yes" or "open" => 1,
                "off" or "false" or "0" or "no" or "closed" => 0,
                _ => double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? (d >= 0.5 ? 1 : 0) : null,
            };
        }
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? ToNormalized(p, v) : null;
    }

    /// <summary>Reads a dot-separated path ("attributes.brightness", "lights.0.on") from a JSON document as text.</summary>
    public static string? ReadJsonPath(string json, string path, out bool found)
    {
        found = false;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return null; }
        using (doc)
        {
            var e = doc.RootElement;
            foreach (var part in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
            {
                if (e.ValueKind == JsonValueKind.Object && TryGetPropertyIgnoreCase(e, part, out var child)) e = child;
                else if (e.ValueKind == JsonValueKind.Array && int.TryParse(part, out var idx) && idx >= 0 && idx < e.GetArrayLength()) e = e[idx];
                else return null;
            }
            found = true;
            return e.ValueKind switch
            {
                JsonValueKind.String => e.GetString(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Null => null,
                _ => e.GetRawText(),
            };
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;
        foreach (var p in obj.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) { value = p.Value; return true; }
        value = default;
        return false;
    }
}
