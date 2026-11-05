using System.Globalization;
using System.Text.Json;
using XTouch.Abstractions;
using XTouch.Abstractions.Targets;
using XTouch.Core.Engine;
using XTouch.Core.Feedback;

namespace XTouch.Service.Control;

/// <summary>
/// HTTP control API for IP controllers (Companion, Node-RED, Home Assistant, Crestron HTTP, ...).
/// Values can be passed in the query string (?value=0.5) or as JSON ({"value":0.5}).
/// </summary>
public static class ControlEndpoints
{
    public static void MapControlEndpoints(this WebApplication app)
    {
        var c = app.MapGroup("/api/control");

        c.MapPost("/strips/{strip:int}/fader", async (int strip, HttpRequest req, ControlActions a) =>
            await Number(req, "value") is { } v ? Result(a.Fader(strip, v)) : Bad("value (0..1) is required"));

        c.MapPost("/strips/{strip:int}/{button:regex(^(mute|solo|rec|select)$)}", async (int strip, string button, HttpRequest req, ControlActions a) =>
        {
            var kind = Enum.Parse<StripButton>(button, ignoreCase: true);
            var raw = await Text(req, "state") ?? await Text(req, "on");
            return ControlActions.TryParseSwitch(raw, out var on) ? Result(a.StripButton(strip, kind, on)) : Bad("state must be on, off or toggle");
        });

        c.MapPost("/strips/{strip:int}/encoder", async (int strip, HttpRequest req, ControlActions a) =>
        {
            if (await Number(req, "delta") is { } d) return Result(a.EncoderDelta(strip, (int)Math.Round(d)));
            if (await Number(req, "value") is { } v) return Result(a.EncoderValue(strip, v));
            return Bad("value (0..1) or delta (steps) is required");
        });

        c.MapPost("/strips/{strip:int}/encoder/push", (int strip, ControlActions a) => Result(a.EncoderPush(strip)));

        c.MapPost("/master/fader", async (HttpRequest req, ControlActions a) =>
            await Number(req, "value") is { } v ? Result(a.Master(v)) : Bad("value (0..1) is required"));

        c.MapPost("/buttons/{name}", async (string name, HttpRequest req, ControlActions a) =>
        {
            var action = (await Text(req, "action"))?.ToLowerInvariant() switch
            {
                "down" => ButtonAction.Down,
                "up" => ButtonAction.Up,
                null or "" or "press" => ButtonAction.Press,
                _ => (ButtonAction?)null,
            };
            return action is { } act ? Result(a.Button(name, act)) : Bad("action must be press, down or up");
        });

        c.MapPost("/bank", async (HttpRequest req, ControlActions a) =>
        {
            if (await Number(req, "delta") is { } d) return Result(a.ShiftBank((int)d));
            if (await Number(req, "offset") is { } o) return Result(a.Bank((int)o));
            return Bad("offset or delta is required");
        });

        c.MapPost("/layer/{id}", (string id, ControlActions a) => Result(a.Layer(id)));

        c.MapGet("/state", (ControlState s) => Results.Ok(new
        {
            bank = s.Status.BankOffset,
            layer = s.Status.Layer,
            items = SurfaceDiff.Compute(null, s.Surface).Select(ToJson),
        }));

        // ----- Target parameters (mixer and IoT) -----
        var p = app.MapGroup("/api/parameters");

        p.MapGet("/", (string? prefix, ControlState s) =>
            s.Parameters(prefix).ToDictionary(kv => kv.Key, kv => ValueJson(kv.Value)));

        p.MapGet("/{**address}", (string address, ControlState s) =>
            s.TryGetParameter(address, out var v) ? Results.Ok(new { address, value = ValueJson(v) }) : Results.NotFound());

        p.MapMethods("/{**address}", ["PUT", "POST"], async (string address, HttpRequest req, ControlActions a) =>
        {
            if (await Number(req, "value") is { } n) return Result(a.SetParameter(address, new ParameterValue(n)));
            if (await Text(req, "value") is { } t)
            {
                if (ControlActions.TryParseSwitch(t, out var on) && on is { } b) return Result(a.SetParameter(address, new ParameterValue(b ? 1 : 0)));
                return Result(a.SetParameter(address, ParameterValue.OfText(t)));
            }
            if (await Text(req, "text") is { } text) return Result(a.SetParameter(address, ParameterValue.OfText(text)));
            return Bad("value is required");
        });

        // ----- Server-Sent Events: live feedback for HTTP-only clients -----
        app.MapGet("/api/events", async (HttpContext ctx, ControlState s, bool? meters, bool? @params) =>
        {
            ctx.Response.Headers.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            var ct = ctx.RequestAborted;
            SurfaceSnapshot? last = null;
            long seq = @params == true ? 0 : s.Sequence;
            int bank = -1;
            string? layer = null;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var surface = s.Surface;
                    if (!ReferenceEquals(surface, last))
                    {
                        var items = SurfaceDiff.Compute(last, surface).Where(i => meters == true || i.Kind != FeedbackKind.Meter).Select(ToJson).ToList();
                        last = surface;
                        if (items.Count > 0) await Write(ctx, "surface", items, ct);
                    }
                    var st = s.Status;
                    if (st.BankOffset != bank || st.Layer != layer)
                    {
                        bank = st.BankOffset;
                        layer = st.Layer;
                        await Write(ctx, "status", new { bank, layer, profile = st.ProfileId }, ct);
                    }
                    if (@params == true)
                    {
                        var changed = s.ChangedSince(seq, out seq);
                        if (changed.Count > 0) await Write(ctx, "parameters", changed.ToDictionary(kv => kv.Key, kv => ValueJson(kv.Value)), ct);
                    }
                    await Task.Delay(50, ct);
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    private static async Task Write(HttpContext ctx, string evt, object data, CancellationToken ct)
    {
        await ctx.Response.WriteAsync($"event: {evt}\ndata: {JsonSerializer.Serialize(data, JsonSerializerOptions.Web)}\n\n", ct);
        await ctx.Response.Body.FlushAsync(ct);
    }

    private static object ToJson(FeedbackItem i) => new
    {
        kind = i.Kind.ToString().ToLowerInvariant(),
        strip = i.Strip == 0 ? (int?)null : i.Strip,
        value = i.Kind is FeedbackKind.Name or FeedbackKind.Value or FeedbackKind.Color or FeedbackKind.Display ? (object?)i.Text : i.Number,
        button = i.Kind == FeedbackKind.Button ? i.Text : null,
    };

    private static object ValueJson(ParameterValue v) => v.Text is not null ? v.Text : v.Number;

    private static IResult Result(string? error) => error is null ? Results.Ok(new { ok = true }) : Bad(error);
    private static IResult Bad(string error) => Results.BadRequest(new { ok = false, error });

    // ----- Reading values from query string or JSON body -----

    private static async Task<JsonElement?> Body(HttpRequest req)
    {
        if (req.HttpContext.Items.TryGetValue("__json", out var cached)) return (JsonElement?)cached;
        JsonElement? body = null;
        if (req.ContentLength is > 0 || req.Headers.TransferEncoding.Count > 0)
        {
            try
            {
                using var doc = await JsonDocument.ParseAsync(req.Body);
                body = doc.RootElement.Clone();
            }
            catch (JsonException) { }
        }
        req.HttpContext.Items["__json"] = body;
        return body;
    }

    private static async Task<string?> Text(HttpRequest req, string name)
    {
        if (req.Query.TryGetValue(name, out var q) && q.Count > 0) return q[0];
        if (await Body(req) is { ValueKind: JsonValueKind.Object } b && b.TryGetProperty(name, out var e))
            return e.ValueKind switch
            {
                JsonValueKind.String => e.GetString(),
                JsonValueKind.True => "on",
                JsonValueKind.False => "off",
                JsonValueKind.Number => e.GetRawText(),
                _ => null,
            };
        return null;
    }

    private static async Task<double?> Number(HttpRequest req, string name) =>
        await Text(req, name) is { } t && double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : null;
}
