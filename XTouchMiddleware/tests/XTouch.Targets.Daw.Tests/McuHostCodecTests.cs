using XTouch.Abstractions;
using XTouch.Abstractions.Targets;
using XTouch.Surface.Mcu;

namespace XTouch.Targets.Daw.Tests;

public class McuHostCodecTests
{
    private static SurfaceFeedback One(params byte[] m) => Assert.Single(McuHostCodec.DecodeFromHost(m).Feedback);

    [Fact]
    public void Decodes_everything_the_renderer_encodes()
    {
        Assert.Equal(new FaderFeedback(3, 1.0), One(McuEncoder.Fader(3, 1.0)));
        Assert.Equal(new LedFeedback(0x10, LedState.On), One(McuEncoder.Led(0x10, LedState.On)));
        Assert.Equal(new LedFeedback(0x5E, LedState.Blink), One(McuEncoder.Led(0x5E, LedState.Blink)));
        Assert.Equal(new LedFeedback(0x5E, LedState.Off), One(0x80, 0x5E, 0x40));
        Assert.Equal(new RingFeedback(2, new RingState(RingMode.BoostCut, 6, true)), One(McuEncoder.Ring(2, new RingState(RingMode.BoostCut, 6, true))));
        Assert.Equal(new MeterFeedback(5, 9), One(McuEncoder.Meter(5, 9)));
        Assert.Equal(new LcdFeedback(56, "Trk 1  "), One(McuEncoder.LcdText(56, "Trk 1  ")));
        Assert.Equal(new DisplayFeedback(0, 'P', false), One(McuEncoder.SevenSegment(0, 'P')));
        Assert.Equal(new DisplayFeedback(11, '9', true), One(McuEncoder.SevenSegment(11, '9', dot: true)));
        Assert.Equal(new DisplayFeedback(4, '3', false), One(McuEncoder.SevenSegment(4, '3')));
        var colors = Assert.IsType<LcdColorFeedback>(One(McuEncoder.LcdColorsMessage([LcdColor.Red, .. Enumerable.Repeat(LcdColor.Cyan, 7)])));
        Assert.Equal(LcdColor.Red, colors.Colors[0]);
    }

    [Fact]
    public void Overload_meter_codes_and_unknown_messages_are_ignored()
    {
        Assert.Empty(McuHostCodec.DecodeFromHost([0xD0, 0x1E]).Feedback);
        Assert.Empty(McuHostCodec.DecodeFromHost([0xC0, 0x01]).Feedback);
        Assert.Empty(McuHostCodec.DecodeFromHost([]).Feedback);
    }

    [Fact]
    public void Answers_the_device_handshake()
    {
        var (_, query) = McuHostCodec.DecodeFromHost([0xF0, 0x00, 0x00, 0x66, 0x14, 0x00, 0xF7]);
        Assert.Equal([0xF0, 0x00, 0x00, 0x66, 0x14, 0x01, .. "XTM0001"u8, 0x01, 0x02, 0x03, 0x04, 0xF7], query);
        var (_, confirm) = McuHostCodec.DecodeFromHost([0xF0, 0x00, 0x00, 0x66, 0x14, 0x02, .. "XTM0001"u8, 1, 2, 3, 4, 0xF7]);
        Assert.Equal(0x03, confirm![5]);
        var (_, version) = McuHostCodec.DecodeFromHost([0xF0, 0x00, 0x00, 0x66, 0x14, 0x13, 0x00, 0xF7]);
        Assert.Equal(0x14, version![5]);
    }

    [Fact]
    public void Reset_commands_clear_the_surface()
    {
        var reset = McuHostCodec.DecodeFromHost([0xF0, 0x00, 0x00, 0x66, 0x14, 0x63, 0xF7]).Feedback;
        Assert.Equal(9, reset.OfType<FaderFeedback>().Count());
        Assert.Contains(reset, f => f is LcdFeedback { Offset: 0, Text.Length: 112 });
        Assert.DoesNotContain(reset, f => f is LedFeedback { Note: >= 0x68 and <= 0x70 });
    }

    [Fact]
    public void Encodes_surface_input_like_an_xtouch()
    {
        Assert.Equal(McuEncoder.Fader(2, 0.5), McuHostCodec.EncodeForHost(new FaderMoved(2, 0.5)));
        Assert.Equal([0x90, 0x6A, 0x7F], McuHostCodec.EncodeForHost(new FaderTouched(2, true)));
        Assert.Equal([0x90, 0x5E, 0x00], McuHostCodec.EncodeForHost(new ButtonChanged(0x5E, false)));
        Assert.Equal([0xB0, 0x13, 0x43], McuHostCodec.EncodeForHost(new EncoderTurned(3, -3)));
        Assert.Equal([0xB0, 0x3C, 0x05], McuHostCodec.EncodeForHost(new JogTurned(5)));
        Assert.Null(McuHostCodec.EncodeForHost(new UnknownMessage([1])));
        // Round trip through the surface decoder:
        Assert.Equal(new EncoderTurned(3, -3), McuDecoder.Decode(McuHostCodec.EncodeForHost(new EncoderTurned(3, -3))));
    }
}
