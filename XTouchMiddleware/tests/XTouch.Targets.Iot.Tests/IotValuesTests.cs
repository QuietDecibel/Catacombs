namespace XTouch.Targets.Iot.Tests;

public class IotValuesTests
{
    private static readonly IotParameterOptions Dimmer = new() { Key = "dimmer", Kind = IotParameterKind.Continuous, Min = 0, Max = 100, StatePath = "Dimmer" };
    private static readonly IotParameterOptions Power = new() { Key = "power", Kind = IotParameterKind.Toggle, StatePath = "POWER" };
    private static readonly Dictionary<string, string> Vars = new() { ["topic"] = "hall", ["entity"] = "light.stage" };

    [Fact]
    public void Scales_between_engine_and_device_units()
    {
        Assert.Equal(50, IotValues.ToDevice(Dimmer, 0.5));
        Assert.Equal(0.25, IotValues.ToNormalized(Dimmer, 25));
        Assert.Equal("50", IotValues.FormatDevice(Dimmer, 50.4));
        Assert.Equal("0.5", IotValues.FormatDevice(new IotParameterOptions { Min = 0, Max = 1 }, 0.5));
    }

    [Fact]
    public void Expands_templates()
    {
        Assert.Equal("cmnd/hall/Dimmer", IotValues.Expand("cmnd/{topic}/Dimmer", Vars));
        Assert.Equal("/cm?cmnd=Dimmer%2075", IotValues.Expand("/cm?cmnd=Dimmer%20{value}", Vars, Dimmer, 0.75));
        Assert.Equal("{\"on\":true}", IotValues.Expand("{\"on\":{bool}}", Vars, Power, 1));
        Assert.Equal("ON", IotValues.Expand("{ONOFF}", Vars, Power, 1));
        Assert.Equal("off", IotValues.Expand("{onoff}", Vars, Power, 0));
        Assert.Equal("191", IotValues.Expand("{byte}", Vars, Dimmer, 0.75));
        Assert.Equal("50", IotValues.Expand("{percent}", Vars, Dimmer, 0.5));
        Assert.Equal("{unknown}", IotValues.Expand("{unknown}", Vars));
    }

    [Theory]
    [InlineData("{\"POWER\":\"ON\"}", 1.0)]
    [InlineData("{\"POWER\":\"OFF\"}", 0.0)]
    [InlineData("{\"Dimmer\":40}", null)] // RESULT message about something else
    public void Parses_toggle_state_from_json(string payload, double? expected) => Assert.Equal(expected, IotValues.ParseState(Power, payload));

    [Theory]
    [InlineData("ON", 1.0)]
    [InlineData("off", 0.0)]
    [InlineData("true", 1.0)]
    [InlineData("\"on\"", 1.0)]
    [InlineData("banana", null)]
    public void Parses_plain_toggle_payloads(string payload, double? expected) =>
        Assert.Equal(expected, IotValues.ParseState(new IotParameterOptions { Kind = IotParameterKind.Toggle }, payload));

    [Fact]
    public void Parses_nested_paths_and_custom_on_state()
    {
        var bri = new IotParameterOptions { Kind = IotParameterKind.Continuous, Min = 0, Max = 255, StatePath = "attributes.brightness" };
        Assert.Equal(1.0, IotValues.ParseState(bri, "{\"state\":\"on\",\"attributes\":{\"brightness\":255}}"));
        Assert.Equal(0.0, IotValues.ParseState(bri, "{\"state\":\"off\",\"attributes\":{\"brightness\":null}}"));
        var ha = new IotParameterOptions { Kind = IotParameterKind.Toggle, StatePath = "state", OnState = "on" };
        Assert.Equal(0.0, IotValues.ParseState(ha, "{\"state\":\"unavailable\"}"));
        Assert.Equal("7", IotValues.ReadJsonPath("{\"a\":[{\"b\":7}]}", "a.0.b", out var found));
        Assert.True(found);
        Assert.Null(IotValues.ReadJsonPath("not json", "a", out found));
        Assert.False(found);
    }

    [Fact]
    public void Presets_fill_in_parameters_and_user_entries_override()
    {
        var d = new IotDeviceOptions
        {
            Id = "plug", Preset = "shelly-gen1", BaseUrl = "http://x",
            Parameters = [new IotParameterOptions { Key = "energy", Kind = IotParameterKind.Continuous }],
        };
        var (driver, ps) = IotPresets.Resolve(d);
        Assert.Equal(IotDriver.Http, driver);
        Assert.Equal(["power", "energy"], ps.Select(p => p.Key));

        var ha = new IotDeviceOptions { Id = "s", Preset = "home-assistant", Vars = { ["entity"] = "light.stage" } };
        Assert.Contains(IotPresets.Resolve(ha).Parameters, p => p.Key == "brightness");
        var sw = new IotDeviceOptions { Id = "s", Preset = "home-assistant", Vars = { ["entity"] = "switch.fan" } };
        Assert.DoesNotContain(IotPresets.Resolve(sw).Parameters, p => p.Key == "brightness");

        Assert.Throws<ArgumentException>(() => IotPresets.Resolve(new IotDeviceOptions { Id = "x", Preset = "nope" }));
    }
}
