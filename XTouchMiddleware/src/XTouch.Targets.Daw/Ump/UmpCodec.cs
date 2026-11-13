namespace XTouch.Targets.Daw.Ump;

/// <summary>
/// Converts between MIDI 1.0 byte messages (what the Mackie Control code speaks) and Universal MIDI Packets
/// (what Windows MIDI Services carries). Only the message types Mackie Control uses are handled:
/// channel voice (MIDI 1.0 and MIDI 2.0) and 7-bit SysEx.
/// </summary>
public static class UmpCodec
{
    public const int TypeMidi1ChannelVoice = 0x2;
    public const int TypeSysEx7 = 0x3;
    public const int TypeMidi2ChannelVoice = 0x4;

    /// <summary>One MIDI 1.0 message as UMP packets (each packet 1 or 2 words). Unsupported messages give none.</summary>
    public static List<uint[]> FromMidi1(ReadOnlySpan<byte> m, int group = 0)
    {
        var packets = new List<uint[]>();
        if (m.Length == 0) return packets;
        uint g = (uint)(group & 0x0F) << 24;
        byte status = m[0];

        if (status is >= 0x80 and < 0xF0)
        {
            int len = (status & 0xF0) is 0xC0 or 0xD0 ? 2 : 3;
            if (m.Length < len) return packets;
            uint d1 = (uint)(m[1] & 0x7F), d2 = len == 3 ? (uint)(m[2] & 0x7F) : 0;
            packets.Add([(uint)TypeMidi1ChannelVoice << 28 | g | (uint)status << 16 | d1 << 8 | d2]);
            return packets;
        }

        if (status == 0xF0)
        {
            int end = m.Length > 1 && m[^1] == 0xF7 ? m.Length - 1 : m.Length;
            var data = m[1..end];
            int chunks = Math.Max(1, (data.Length + 5) / 6);
            Span<uint> b = stackalloc uint[6];
            for (int c = 0; c < chunks; c++)
            {
                var part = data.Slice(c * 6, Math.Min(6, data.Length - c * 6));
                uint form = chunks == 1 ? 0u : c == 0 ? 1u : c == chunks - 1 ? 3u : 2u; // complete / start / continue / end
                b.Clear();
                for (int i = 0; i < part.Length; i++) b[i] = (uint)(part[i] & 0x7F);
                uint w0 = (uint)TypeSysEx7 << 28 | g | form << 20 | (uint)part.Length << 16 | b[0] << 8 | b[1];
                uint w1 = b[2] << 24 | b[3] << 16 | b[4] << 8 | b[5];
                packets.Add([w0, w1]);
            }
        }
        return packets;
    }

    /// <summary>Number of 32-bit words in a packet, from its message type (first nibble).</summary>
    public static int WordCount(uint word0) => (word0 >> 28) switch
    {
        0x0 or 0x1 or 0x2 or 0x6 or 0x7 => 1,
        0x3 or 0x4 or 0x8 or 0x9 or 0xA => 2,
        0xB or 0xC => 3,
        _ => 4,
    };
}

/// <summary>Turns incoming UMP packets back into MIDI 1.0 messages, reassembling SysEx split across packets.</summary>
public sealed class UmpToMidi1
{
    private readonly List<byte> _sysex = [];
    private bool _inSysex;

    /// <summary>Returns the complete MIDI 1.0 message this packet finishes, or null.</summary>
    public byte[]? Convert(ReadOnlySpan<uint> words)
    {
        if (words.Length == 0) return null;
        uint w0 = words[0];
        switch ((int)(w0 >> 28))
        {
            case UmpCodec.TypeMidi1ChannelVoice:
            {
                byte status = (byte)(w0 >> 16);
                byte d1 = (byte)((w0 >> 8) & 0x7F), d2 = (byte)(w0 & 0x7F);
                return (status & 0xF0) is 0xC0 or 0xD0 ? [status, d1] : [status, d1, d2];
            }

            case UmpCodec.TypeMidi2ChannelVoice when words.Length >= 2:
                return FromMidi2(w0, words[1]);

            case UmpCodec.TypeSysEx7 when words.Length >= 2:
            {
                uint form = (w0 >> 20) & 0xF;
                int count = (int)Math.Min((w0 >> 16) & 0xF, 6);
                uint w1 = words[1];
                Span<byte> b = [(byte)((w0 >> 8) & 0x7F), (byte)(w0 & 0x7F), (byte)((w1 >> 24) & 0x7F), (byte)((w1 >> 16) & 0x7F), (byte)((w1 >> 8) & 0x7F), (byte)(w1 & 0x7F)];
                if (form is 0 or 1) { _sysex.Clear(); _inSysex = true; }
                if (!_inSysex) return null; // continue/end without a start
                for (int i = 0; i < count; i++) _sysex.Add(b[i]);
                if (form is 0 or 3)
                {
                    _inSysex = false;
                    return [0xF0, .. _sysex, 0xF7];
                }
                return null;
            }
        }
        return null;
    }

    /// <summary>MIDI 2.0 channel voice → MIDI 1.0 (the subset a control surface needs).</summary>
    private static byte[]? FromMidi2(uint w0, uint w1)
    {
        int opcode = (int)((w0 >> 20) & 0xF), channel = (int)((w0 >> 16) & 0xF);
        byte index = (byte)((w0 >> 8) & 0x7F);
        byte Status(int op) => (byte)(op << 4 | channel);
        switch (opcode)
        {
            case 0x9:
            {
                int vel = (int)(w1 >> 25);
                if (vel == 0 && (w1 >> 16) != 0) vel = 1; // a MIDI 2.0 note-on is never a note-off
                return [Status(0x9), index, (byte)vel];
            }
            case 0x8: return [Status(0x8), index, (byte)(w1 >> 25)];
            case 0xB: return [Status(0xB), index, (byte)(w1 >> 25)];
            case 0xD: return [Status(0xD), (byte)(w1 >> 25)];
            case 0xC: return [Status(0xC), (byte)((w1 >> 24) & 0x7F)];
            case 0xE:
            {
                uint v14 = w1 >> 18;
                return [Status(0xE), (byte)(v14 & 0x7F), (byte)(v14 >> 7)];
            }
            default: return null;
        }
    }
}
