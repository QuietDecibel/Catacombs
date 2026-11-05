using XTouch.Abstractions;
using XTouch.Abstractions.Targets;
using XTouch.Core.Engine;
using XTouch.Core.Feedback;
using static XTouch.Abstractions.Mcu.McuConstants;

namespace XTouch.Core.Tests;

public class IpControlAndMultiTargetTests
{
    [Fact]
    public void Absolute_strip_buttons_only_send_when_state_differs()
    {
        var rig = new TestRig();
        rig.RemoteChange("ch/01/mix/on", new ParameterValue(1)); // not muted
        rig.Command(new SetStripButton(0, StripButton.Mute, true));
        Assert.Equal(0, Assert.Single(rig.SetsSent()).Value.Number); // mix/on 0 = muted
        rig.Command(new SetStripButton(0, StripButton.Mute, true));  // already muted: nothing sent
        Assert.Single(rig.SetsSent());
        rig.Command(new SetStripButton(0, StripButton.Mute, null));  // toggle
        Assert.Equal(1, rig.SetsSent()[^1].Value.Number);
        Assert.Equal(LedState.Off, rig.Surface.Leds[MuteBase]);
    }

    [Fact]
    public void Absolute_select_and_encoder_value()
    {
        var rig = new TestRig();
        rig.Command(new SetStripButton(2, StripButton.Select, true));
        Assert.Equal(LedState.On, rig.Surface.Leds[SelectBase + 2]);
        rig.Command(new SetStripButton(2, StripButton.Select, true));
        Assert.Equal(LedState.On, rig.Surface.Leds[SelectBase + 2]);

        rig.Command(new SetEncoderValue(1, 0.8));
        var set = rig.SetsSent()[^1];
        Assert.Equal("ch/02/mix/pan", set.Address.Value);
        Assert.Equal(0.8, set.Value.Number, 6);
        Assert.Equal(0.8, rig.Surface.EncoderValues[1], 6);
    }

    [Fact]
    public void Qualified_addresses_route_to_the_named_adapter()
    {
        var rig = new TestRig();
        rig.Command(new SetTargetValue("iot:stage-lights/power", new ParameterValue(1)));
        var sent = Assert.Single(rig.Iot.Received.OfType<SetParameter>());
        Assert.Equal("stage-lights/power", sent.Address.Value);
        Assert.Empty(rig.SetsSent()); // nothing went to the mixer

        rig.Command(new SetTargetValue("ch/09/mix/fader", new ParameterValue(0.4)));
        Assert.Equal("ch/09/mix/fader", Assert.Single(rig.SetsSent()).Address.Value);
    }

    [Fact]
    public void Profile_buttons_can_drive_iot_devices_and_follow_their_state()
    {
        var rig = new TestRig(); // default profile: F7 → iot:stage-lights/power
        rig.Input(new ButtonChanged(F1 + 6, true));
        var sent = Assert.Single(rig.Iot.Received.OfType<SetParameter>());
        Assert.Equal("stage-lights/power", sent.Address.Value);
        Assert.Equal(1, sent.Value.Number);
        Assert.Equal(LedState.On, rig.Surface.Leds[F1 + 6]);

        // Someone switches the lights off elsewhere: the LED follows.
        rig.Engine.Handle(new FromTarget("iot", new ParameterChanged("stage-lights/power", new ParameterValue(0))));
        Assert.Equal(LedState.Off, rig.Surface.Leds[F1 + 6]);
        Assert.Equal(0, rig.Engine.Mixer.Get("iot:stage-lights/power")!.Value.Number);
    }

    [Fact]
    public void Iot_events_never_collide_with_mixer_addresses()
    {
        var rig = new TestRig();
        rig.Engine.Handle(new FromTarget("iot", new ParameterChanged("ch/01/mix/fader", new ParameterValue(0.1))));
        Assert.Null(rig.Engine.Mixer.Get("ch/01/mix/fader"));
        Assert.NotNull(rig.Engine.Mixer.Get("iot:ch/01/mix/fader"));
    }

    [Theory]
    [InlineData("iot:lamp/power", true, "iot", "lamp/power")]
    [InlineData("ch/01/mix/fader", false, "", "ch/01/mix/fader")]
    [InlineData("-stat/solosw/01", false, "", "-stat/solosw/01")]
    [InlineData("a/b:c", false, "", "a/b:c")]
    public void Address_qualification(string address, bool split, string id, string raw)
    {
        Assert.Equal(split, TargetAddress.TrySplit(address, out var a, out var r));
        Assert.Equal(id, a);
        Assert.Equal(raw, r.Value);
    }

    [Fact]
    public void Profile_target_field_qualifies_addresses()
    {
        var doc = Profiles.DefaultProfiles.X32();
        var compiled = Profiles.ProfileCompiler.Compile(doc);
        Assert.Equal("iot:stage-lights/power", compiled.Buttons[F1 + 6].Address.Value);
        Assert.Equal("config/mute/1", compiled.Buttons[F1].Address.Value);
    }
}

public class SurfaceDiffTests
{
    [Fact]
    public void Full_refresh_lists_every_strip_control()
    {
        var items = SurfaceDiff.Compute(null, new SurfaceState().Snapshot());
        Assert.Equal(8, items.Count(i => i.Kind == FeedbackKind.Fader));
        Assert.Equal(8, items.Count(i => i.Kind == FeedbackKind.Name));
        Assert.Single(items, i => i.Kind == FeedbackKind.Master);
        Assert.Single(items, i => i.Kind == FeedbackKind.Display);
        Assert.DoesNotContain(items, i => i.Kind == FeedbackKind.Button); // unlit buttons are not listed on refresh
    }

    [Fact]
    public void Only_changes_are_reported_with_one_based_strips()
    {
        var state = new SurfaceState();
        var before = state.Snapshot();
        state.Faders[2] = 0.5;
        state.Leds[MuteBase + 7] = LedState.On;
        state.Leds[F1] = LedState.On;
        state.LcdTop[0] = " Kick  ";
        var items = SurfaceDiff.Compute(before, state.Snapshot());
        Assert.Equal(4, items.Count);
        Assert.Contains(new FeedbackItem(FeedbackKind.Fader, 3, 0.5, null), items);
        Assert.Contains(new FeedbackItem(FeedbackKind.Mute, 8, 1, null), items);
        Assert.Contains(new FeedbackItem(FeedbackKind.Button, 0, 1, "F1"), items);
        Assert.Contains(new FeedbackItem(FeedbackKind.Name, 1, 0, "Kick"), items);
        Assert.Empty(SurfaceDiff.Compute(state.Snapshot(), state.Snapshot()));
    }
}
