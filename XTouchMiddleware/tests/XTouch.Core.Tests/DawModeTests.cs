using XTouch.Abstractions;
using XTouch.Abstractions.Mcu;
using XTouch.Abstractions.Targets;
using XTouch.Core.Engine;
using XTouch.Core.Profiles;
using static XTouch.Abstractions.Mcu.McuConstants;

namespace XTouch.Core.Tests;

public class DawModeTests
{
    private static TestRig DawRig(Action<ProfileDocument>? edit = null)
    {
        var rig = new TestRig();
        var doc = DefaultProfiles.DawMcu();
        edit?.Invoke(doc);
        rig.Command(new ActivateProfile(ProfileCompiler.Compile(doc)));
        return rig;
    }

    private static void Feedback(TestRig rig, SurfaceFeedback f) => rig.Engine.Handle(new FromTarget("daw", f));

    private static List<SurfaceEvent> Forwarded(TestRig rig) =>
        rig.Daw.Received.OfType<ForwardSurfaceEvent>().Select(f => f.Event).ToList();

    [Fact]
    public void Daw_profile_is_valid_without_channels()
    {
        var compiled = ProfileCompiler.Compile(DefaultProfiles.DawMcu());
        Assert.True(compiled.IsPassthrough);
        Assert.Equal("daw", compiled.Target);
    }

    [Fact]
    public void Surface_input_is_forwarded_to_the_daw_not_the_mixer()
    {
        var rig = DawRig();
        rig.Input(new FaderTouched(2, true));
        rig.Input(new FaderMoved(2, 0.4));
        rig.Input(new ButtonChanged(BankRight, true));
        rig.Input(new EncoderTurned(1, -2));
        Assert.Equal(
            [new FaderTouched(2, true), new FaderMoved(2, 0.4), new ButtonChanged(BankRight, true), new EncoderTurned(1, -2)],
            Forwarded(rig));
        Assert.Empty(rig.SetsSent());
        Assert.Equal(0.4, rig.Surface.Faders[2]);
    }

    [Fact]
    public void Daw_feedback_drives_the_surface()
    {
        var rig = DawRig();
        Feedback(rig, new FaderFeedback(0, 0.6));
        Feedback(rig, new LedFeedback(MuteBase + 1, LedState.On));
        Feedback(rig, new LcdFeedback(0, "Kick   Snare  "));
        Feedback(rig, new LcdFeedback(56 + 7, " -3.0  "));
        Feedback(rig, new RingFeedback(3, new RingState(RingMode.Wrap, 11, false)));
        Feedback(rig, new MeterFeedback(4, 9));
        Feedback(rig, new DisplayFeedback(2, '1', true));
        Feedback(rig, new LedFeedback(AssignSend, LedState.On));

        Assert.Equal(0.6, rig.Surface.Faders[0]);
        Assert.Equal(LedState.On, rig.Surface.Leds[MuteBase + 1]);
        Assert.Equal("Kick   ", rig.Surface.LcdTop[0]);
        Assert.Equal("Snare  ", rig.Surface.LcdTop[1]);
        Assert.Equal(" -3.0  ", rig.Surface.LcdBottom[1]);
        Assert.Equal(1.0, rig.Surface.EncoderValues[3]);
        Assert.Equal(9, rig.Surface.Meters[4]);
        Assert.Equal('1', rig.Surface.Display[2]);
        Assert.True(rig.Surface.DisplayDots[2]);
    }

    [Fact]
    public void Touched_faders_ignore_daw_echoes()
    {
        var rig = DawRig();
        rig.Input(new FaderTouched(5, true));
        rig.Input(new FaderMoved(5, 0.9));
        Feedback(rig, new FaderFeedback(5, 0.2));
        Assert.Equal(0.9, rig.Surface.Faders[5]);
    }

    [Fact]
    public void Reserved_buttons_stay_local_for_iot()
    {
        var rig = DawRig(d => d.Buttons["F8"] = new() { Target = "iot", Address = "house-lights/power", Converter = "toggle" });
        rig.Input(new ButtonChanged(F1 + 7, true));
        Assert.DoesNotContain(Forwarded(rig), e => e is ButtonChanged { Note: F1 + 7 });
        Assert.Equal("house-lights/power", Assert.Single(rig.Iot.Received.OfType<SetParameter>()).Address.Value);
        Assert.Equal(LedState.On, rig.Surface.Leds[F1 + 7]);
        Feedback(rig, new LedFeedback(F1 + 7, LedState.Off)); // the DAW cannot override a reserved LED
        Assert.Equal(LedState.On, rig.Surface.Leds[F1 + 7]);
    }

    [Fact]
    public void Ip_commands_become_presses_for_the_daw()
    {
        var rig = DawRig();
        rig.Command(new ShiftBank(9));
        rig.Command(new SetLayer("EQ"));
        Feedback(rig, new LedFeedback(MuteBase + 2, LedState.On));
        rig.Command(new SetStripButton(2, StripButton.Mute, true));  // already on → nothing
        rig.Command(new SetStripButton(2, StripButton.Mute, false)); // on → press to turn off
        var presses = Forwarded(rig).OfType<ButtonChanged>().Where(b => b.IsPressed).Select(b => b.Note).ToList();
        Assert.Equal([BankRight, ChannelRight, AssignEq, MuteBase + 2], presses);
    }

    [Fact]
    public void Status_reports_daw_mode_and_the_lit_assign_button()
    {
        var rig = DawRig();
        Feedback(rig, new LedFeedback(AssignPan, LedState.On));
        EngineStatus? status = null;
        var engine = new ControlEngine(rig.Channel, new TargetRegistry([rig.Daw]), new NullSink(), new Capture(s => status = s),
            ProfileCompiler.Compile(DefaultProfiles.DawMcu()), Microsoft.Extensions.Logging.Abstractions.NullLogger<ControlEngine>.Instance);
        engine.Handle(new FromTarget("daw", new LedFeedback(AssignPan, LedState.On)));
        engine.Publish();
        Assert.Equal("Passthrough", status!.Mode);
        Assert.Equal("PAN", status.Layer);
        Assert.Contains(("EQ", "EQ"), status.Layers);
    }

    [Fact]
    public void Without_a_daw_the_lcd_says_so_and_switching_back_restores_the_mixer()
    {
        var rig = new TestRig();
        var daw = new Targets.LoopbackTarget("daw"); // never started → not connected
        var engine = new ControlEngine(rig.Channel, new TargetRegistry([rig.Target, daw]), new NullSink(), new NullStateBroadcaster(),
            ProfileCompiler.Compile(DefaultProfiles.DawMcu()), Microsoft.Extensions.Logging.Abstractions.NullLogger<ControlEngine>.Instance);
        Assert.Contains("Waiting for a DAW", string.Concat(engine.Surface.LcdTop));

        engine.Handle(new ActivateProfile(ProfileCompiler.Compile(DefaultProfiles.X32())));
        Assert.Equal(" Ch 1  ", engine.Surface.LcdTop[0]);
        Assert.DoesNotContain("Waiting", string.Concat(engine.Surface.LcdTop));
    }

    private sealed class NullSink : IFeedbackSink { public void Publish(SurfaceSnapshot desired) { } }
    private sealed class Capture(Action<EngineStatus> onStatus) : IStateBroadcaster
    {
        public void Publish(SurfaceSnapshot surface, EngineStatus status, IReadOnlyDictionary<string, ParameterValue>? mixerChanges) => onStatus(status);
    }
}
