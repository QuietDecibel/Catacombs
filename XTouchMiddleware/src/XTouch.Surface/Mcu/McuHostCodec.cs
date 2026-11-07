using System.Text;
using XTouch.Abstractions;
using XTouch.Abstractions.Targets;
using static XTouch.Abstractions.Mcu.McuConstants;

namespace XTouch.Surface.Mcu;

/// <summary>
/// The surface side of the Mackie Control protocol, used when the middleware poses as a control surface to a DAW:
/// decodes what the DAW (host) sends, encodes surface input for the DAW, and answers the device handshake.
/// </summary>
public static class McuHostCodec
{
    /// <summary>7-byte serial number reported in the handshake.</summary>
    public static readonly byte[] Serial = "XTM0001"u8.ToArray();

    public const byte QueryDevice = 0x00;
    public const byte HostConnectionQueryReply = 0x01;
    public const byte HostConnectionReply = 0x02;
    public const byte HostConnectionConfirmation = 0x03;
    public const byte VersionRequest = 0x13;
    public const byte VersionReply = 0x14;
    public const byte AllFadersToMinimum = 0x61;
    public const byte AllLedsOff = 0x62;
    public const byte Reset = 0x63;

    /// <summary>
    /// Decodes one message from the DAW. Returns the feedback it carries (possibly several items, e.g. a reset) and,
    /// for handshake requests, the reply to send back.
    /// </summary>
    public static (IReadOnlyList<SurfaceFeedback> Feedback, byte[]? Reply) DecodeFromHost(ReadOnlySpan<byte> m)
    {
        if (m.Length == 0) return ([], null);
        int status = m[0] & 0xF0, channel = m[0] & 0x0F;
        switch (status)
        {
            case 0xE0 when m.Length >= 3 && channel <= MasterFader:
                return ([new FaderFeedback(channel, ((m[2] << 7) | m[1]) / 16383.0)], null);

            case 0x90 when m.Length >= 3 && m[1] <= LastLedNote:
                return ([new LedFeedback(m[1], m[2] switch { 0 => LedState.Off, 1 => LedState.Blink, _ => LedState.On })], null);

            case 0x80 when m.Length >= 3 && m[1] <= LastLedNote:
                return ([new LedFeedback(m[1], LedState.Off)], null);

            case 0xB0 when m.Length >= 3:
            {
                int cc = m[1], v = m[2];
                if (cc is >= RingBase and < RingBase + Strips)
                    return ([new RingFeedback(cc - RingBase, new RingState((RingMode)((v >> 4) & 3), v & 0x0F, (v & 0x40) != 0))], null);
                if (cc is >= SevenSegBase and < SevenSegBase + SevenSegDigits)
                {
                    int index = cc switch
                    {
                        SevenSegBase + 11 => 0,                       // assignment left
                        SevenSegBase + 10 => 1,                       // assignment right
                        _ => SevenSegDigits - 1 - (cc - SevenSegBase), // timecode, right to left
                    };
                    int code = v & 0x3F;
                    char c = code < 0x20 ? (char)(code + 0x40) : (char)code;
                    return ([new DisplayFeedback(index, c, (v & 0x40) != 0)], null);
                }
                break;
            }

            case 0xD0 when m.Length >= 2:
            {
                int strip = (m[1] >> 4) & 0x0F, level = m[1] & 0x0F;
                if (strip < Strips && level <= MeterMax) return ([new MeterFeedback(strip, level)], null);
                break; // 0xE / 0xF = overload set / clear: not mirrored
            }

            case 0xF0 when m.Length >= 7 && m[1] == 0x00 && m[2] == 0x00 && m[3] == 0x66 && m[4] is DeviceIdMain:
                return DecodeSysEx(m);
        }
        return ([], null);
    }

    private static (IReadOnlyList<SurfaceFeedback>, byte[]?) DecodeSysEx(ReadOnlySpan<byte> m)
    {
        byte cmd = m[5];
        var body = m[6..^(m[^1] == 0xF7 ? 1 : 0)];
        switch (cmd)
        {
            case LcdWrite when body.Length >= 1:
                return ([new LcdFeedback(body[0], Encoding.ASCII.GetString(body[1..]).Replace('\0', ' '))], null);

            case LcdColors when body.Length >= Strips:
                return ([new LcdColorFeedback(body[..Strips].ToArray().Select(b => (LcdColor)(b & 0x07)).ToArray())], null);

            case QueryDevice:
                // Reply with serial + a 4-byte challenge. Hosts that check the challenge answer with 0x02; we accept any answer.
                return ([], Sysex(HostConnectionQueryReply, [.. Serial, 0x01, 0x02, 0x03, 0x04]));

            case HostConnectionReply:
                return ([], Sysex(HostConnectionConfirmation, Serial));

            case VersionRequest:
                return ([], Sysex(VersionReply, "V1.22"u8.ToArray()));

            case AllFadersToMinimum:
                return (Enumerable.Range(0, Strips + 1).Select(s => (SurfaceFeedback)new FaderFeedback(s, 0)).ToList(), null);

            case AllLedsOff:
                return (AllLedsOffFeedback(), null);

            case Reset:
            {
                var list = new List<SurfaceFeedback>();
                list.AddRange(Enumerable.Range(0, Strips + 1).Select(s => new FaderFeedback(s, 0)));
                list.AddRange(AllLedsOffFeedback());
                list.Add(new LcdFeedback(0, new string(' ', LcdLineLength * 2)));
                return (list, null);
            }
        }
        return ([], null);
    }

    private static List<SurfaceFeedback> AllLedsOffFeedback() =>
        Enumerable.Range(0, LastLedNote + 1)
            .Where(n => n is < FaderTouchBase or > FaderTouchBase + MasterFader)
            .Select(n => (SurfaceFeedback)new LedFeedback(n, LedState.Off)).ToList();

    private static byte[] Sysex(byte cmd, ReadOnlySpan<byte> data) => [0xF0, 0x00, 0x00, 0x66, DeviceIdMain, cmd, .. data, 0xF7];

    /// <summary>Encodes a surface input event the way an X-Touch in MC mode sends it.</summary>
    public static byte[]? EncodeForHost(SurfaceEvent e) => e switch
    {
        FaderMoved f when f.Strip <= MasterFader => McuEncoder.Fader(f.Strip, f.Value),
        FaderTouched t when t.Strip <= MasterFader => [0x90, (byte)(FaderTouchBase + t.Strip), (byte)(t.IsTouched ? 0x7F : 0x00)],
        ButtonChanged b when b.Note is >= 0 and <= 0x7F => [0x90, (byte)b.Note, (byte)(b.IsPressed ? 0x7F : 0x00)],
        EncoderTurned enc when enc.Strip < Strips => [0xB0, (byte)(VPotBase + enc.Strip), Relative(enc.Delta)],
        JogTurned j => [0xB0, (byte)Jog, Relative(j.Delta)],
        _ => null,
    };

    private static byte Relative(int delta) => delta < 0 ? (byte)(0x40 | Math.Min(-delta, 63)) : (byte)Math.Min(delta, 63);
}
