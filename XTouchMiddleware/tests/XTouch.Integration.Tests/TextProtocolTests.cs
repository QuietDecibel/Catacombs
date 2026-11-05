using XTouch.Core.Engine;
using XTouch.Service.Control;

namespace XTouch.Integration.Tests;

public class TextProtocolTests
{
    private static (TextProtocolSession Session, EngineChannel Engine) New(string? token = null)
    {
        var engine = new EngineChannel();
        var state = new ControlState();
        return (new TextProtocolSession(new ControlActions(engine, state), state, token), engine);
    }

    private static List<EngineInput> Drain(EngineChannel e)
    {
        var list = new List<EngineInput>();
        while (e.Reader.TryRead(out var i)) list.Add(i);
        return list;
    }

    [Theory]
    [InlineData("FADER 3 0.5", "OK")]
    [InlineData("fader master 1", "OK")]
    [InlineData("MUTE 1", "OK")]
    [InlineData("MUTE 1 maybe", "ERR state must be ON, OFF or TOGGLE")]
    [InlineData("FADER 0 0.5", "ERR strip must be 1..8")]
    [InlineData("FADER 1 2", "ERR fader value must be between 0 and 1")]
    [InlineData("PRESS PLAY", "OK")]
    [InlineData("PRESS NOPE", "ERR unknown button 'NOPE'")]
    [InlineData("ENCODER 2 +3", "OK")]
    [InlineData("ENCODER 2 0.25", "OK")]
    [InlineData("BANK -8", "OK")]
    [InlineData("SET \"ch/01/config/name\" \"Lead Vox\"", "OK")]
    [InlineData("", null)]
    public void Commands(string line, string? expected)
    {
        var (s, _) = New();
        var result = s.Execute(line);
        if (expected is null) Assert.Empty(result);
        else Assert.Equal(expected, Assert.Single(result));
    }

    [Fact]
    public void Commands_become_engine_inputs()
    {
        var (s, e) = New();
        s.Execute("MUTE 4 OFF");
        s.Execute("SET iot:lamp/power ON");
        s.Execute("SET ch/01/config/name \"Lead Vox\"");
        s.Execute("ENCODER 2 -2");
        var inputs = Drain(e);
        Assert.Contains(new SetStripButton(3, StripButton.Mute, false), inputs);
        Assert.Contains(inputs, i => i is SetTargetValue { Address.Value: "iot:lamp/power", Value.Number: 1 });
        Assert.Contains(inputs, i => i is SetTargetValue { Address.Value: "ch/01/config/name", Value.Text: "Lead Vox" });
        Assert.Contains(inputs, i => i is FromSurface { Event: XTouch.Abstractions.EncoderTurned { Strip: 1, Delta: -2 } });
    }

    [Fact]
    public void Token_is_required_when_configured()
    {
        var (s, e) = New("s3cret");
        Assert.StartsWith("ERR authentication required", s.Execute("FADER 1 0.5")[0]);
        Assert.Empty(Drain(e));
        Assert.StartsWith("ERR", s.Execute("AUTH wrong")[0]);
        Assert.Equal("OK", s.Execute("AUTH s3cret")[0]);
        Assert.Equal("OK", s.Execute("FADER 1 0.5")[0]);
    }

    [Fact]
    public void Tokenizer_handles_quotes_and_escapes() =>
        Assert.Equal(["SET", "a/b", "say \"hi\" now", "x"], TextProtocolSession.Tokenize("SET a/b \"say \\\"hi\\\" now\" x"));

    [Fact]
    public void Quit_closes_the_session()
    {
        var (s, _) = New();
        Assert.Equal("BYE", s.Execute("QUIT")[0]);
        Assert.True(s.Closed);
    }
}
