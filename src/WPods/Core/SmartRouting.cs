using System.Buffers.Binary;
using System.Text;

namespace WPods.Core;

/// <summary>
/// Smart routing messages between the devices connected to the same AirPods, relayed by them: opcode 0x10 + receiver
/// address (reversed) + u16 length + 0x01 + an OPACK dictionary; received as 0x11 with the sender's address.
/// Keys and values as documented by LibrePods (GPL-3.0).
/// </summary>
internal static class SmartRouting
{
    private const int FullScore = 301;

    public static byte[] Owns(bool on) => Aap.Setting(Aap.OwnsConnectionId, on ? (byte)1 : (byte)0);

    public static byte[] NewDevice(ulong to, ulong self, string name) => Relay(to, new Opack(5)
        .Add("idleTime", 0).Add("newTipi", true).Add("btAddress", Text(self)).Add("btName", name).Add("nearbyAudioScore", 6));

    public static byte[] MediaInfo(ulong to, ulong self, string name, bool playing) => Relay(to, new Opack(5)
        .Add("playingApp", "NA").Add("hostStreamingState", playing ? "YES" : "NO").Add("btAddress", Text(self)).Add("btName", name)
        .Add("otherDeviceAudioCategory", playing ? FullScore : 100));

    /// <summary>The other device shows "Moved to ...".</summary>
    public static byte[] ShowMoved(ulong to) => Relay(to, new Opack(6)
        .Add("SmartRoutingKeyShowNearbyUI", true).Add("localscore", FullScore).Add("reason", "Hijackv2")
        .Add("audioRoutingScore", FullScore).Add("audioRoutingSetOwnershipToFalse", true).Add("remotescore", FullScore));

    /// <summary>Asks the other device to give up the AirPods.</summary>
    public static byte[] Hijack(ulong to) => Relay(to, new Opack(5)
        .Add("localscore", 100).Add("reason", "Hijackv2").Add("audioRoutingScore", FullScore)
        .Add("audioRoutingSetOwnershipToFalse", true).Add("remotescore", FullScore));

    /// <summary>The user undid the other device's takeover here.</summary>
    public static byte[] TakeBack(ulong to) => Relay(to, new Opack(3)
        .Add("audioRoutingSetOwnershipToFalse", true).Add("audioRoutingShowReverseUI", true).Add("reason", "ReverseBannerTapped"));

    /// <summary>The sender's name ("btName") in a relayed message, or null.</summary>
    public static string? DeviceName(ReadOnlySpan<byte> p)
    {
        int at = p.IndexOf("btName"u8);
        if (at < 0 || (at += 6) >= p.Length)
        {
            return null;
        }
        // OPACK string: 0x40 + length up to 32, or 0x61 and a length byte.
        int length = p[at] is >= 0x40 and <= 0x60 ? p[at] - 0x40 : p[at] == 0x61 && at + 1 < p.Length ? p[++at] : -1;
        return length >= 0 && at + 1 + length <= p.Length ? Encoding.UTF8.GetString(p.Slice(at + 1, length)) : null;
    }

    /// <summary>A relayed message in which the sender takes the AirPods.</summary>
    public static bool IsHijack(ReadOnlySpan<byte> p) =>
        p.Length > 14 && p[4] == 0x11 && p[5] == 0 && p.IndexOf("audioRoutingSetOwnershipToFalse\u0001"u8) >= 0;

    /// <summary>A relayed message as readable text for the log: letters and digits as they are, other bytes as hex.</summary>
    public static string Describe(ReadOnlySpan<byte> p)
    {
        var text = new StringBuilder();
        for (int i = 15; i < p.Length; i++)
        {
            byte b = p[i];
            _ = b is >= 0x20 and < 0x7F ? text.Append((char)b) : text.Append('<').Append(b.ToString("X2")).Append('>');
        }
        return text.ToString();
    }

    /// <summary>0x2E: u8, u8, count, then per device address and two info bytes.</summary>
    public static List<ulong>? ConnectedDevices(ReadOnlySpan<byte> p)
    {
        if (p.Length < 9 || p[4] != 0x2E || p[5] != 0)
        {
            return null;
        }
        var list = new List<ulong>();
        for (int i = 0, at = 9; i < p[8] && at + 8 <= p.Length; i++, at += 8)
        {
            list.Add(BinaryPrimitives.ReadUInt64BigEndian([0, 0, .. p.Slice(at, 6)]));
        }
        return list;
    }

    /// <summary>
    /// Addresses in 0x2E whose device is ready for messages: first info byte 02 (00 = only just connected, 01 = opening).
    /// </summary>
    public static List<ulong> ReadyDevices(ReadOnlySpan<byte> p)
    {
        var list = new List<ulong>();
        for (int i = 0, at = 9; i < p[8] && at + 8 <= p.Length; i++, at += 8)
        {
            if (p[at + 6] == 0x02)
            {
                list.Add(BinaryPrimitives.ReadUInt64BigEndian([0, 0, .. p.Slice(at, 6)]));
            }
        }
        return list;
    }

    /// <summary>A relayed message that says whether the sender plays something (see <see cref="IsPlaying"/>).</summary>
    public static bool SaysWhetherItPlays(ReadOnlySpan<byte> p) =>
        p.Length > 14 && p[4] == 0x11 && p[5] == 0 && p.IndexOf("treamingState"u8) >= 0;

    /// <summary>
    /// The sender plays media: streaming state YES with the full audio category (301). System sounds and the moment
    /// after losing the AirPods come with category 100.
    /// </summary>
    public static bool IsPlaying(ReadOnlySpan<byte> p) =>
        p.Length > 14 && p[4] == 0x11 && p[5] == 0 && p.IndexOf("treamingStateCYES"u8) >= 0
        && p.IndexOf("otherDeviceAudioCategory1-"u8) >= 0;

    /// <summary>0x0E: who plays through the AirPods (address reversed) and what: bit 0 call, bit 1 media.</summary>
    public static (ulong Address, byte Kind)? AudioSource(ReadOnlySpan<byte> p) =>
        p.Length == 13 && p[4] == 0x0E && p[5] == 0
            ? (BinaryPrimitives.ReadUInt64LittleEndian([.. p.Slice(6, 6), 0, 0]), (byte)(p[12] & 0x03))
            : null;

    private static string Text(ulong address) =>
        string.Join(':', Enumerable.Range(0, 6).Select(i => ((byte)(address >> (40 - 8 * i))).ToString("X2")));

    private static byte[] Relay(ulong to, Opack body)
    {
        byte[] content = body.ToArray();
        byte[] p = new byte[14 + 1 + content.Length];
        p[0] = 0x04;
        p[2] = 0x04;
        p[4] = 0x10;
        Span<byte> address = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(address, to);
        address[..6].CopyTo(p.AsSpan(6));
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(12), (ushort)(content.Length + 1));
        p[14] = 0x01;
        content.CopyTo(p, 15);
        return p;
    }

    // Apple's OPACK, the part needed here: dictionaries under 15 entries, strings up to 255 bytes, small ints, bools.
    // Written without back references, which readers must accept.
    private sealed class Opack
    {
        private readonly List<byte> _data = [];

        public Opack(int entries) => _data.Add((byte)(0xE0 | entries));

        public byte[] ToArray() => [.. _data];

        public Opack Add(string key, string value) => String(key).String(value);

        public Opack Add(string key, bool value)
        {
            String(key);
            _data.Add(value ? (byte)0x01 : (byte)0x02);
            return this;
        }

        public Opack Add(string key, int value)
        {
            String(key);
            if (value < 0x28)
            {
                _data.Add((byte)(0x08 + value));
            }
            else if (value <= sbyte.MaxValue)
            {
                _data.AddRange([0x30, (byte)value]);
            }
            else
            {
                _data.AddRange([0x31, (byte)value, (byte)(value >> 8)]);
            }
            return this;
        }

        private Opack String(string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            if (bytes.Length <= 0x20)
            {
                _data.Add((byte)(0x40 + bytes.Length));
            }
            else
            {
                _data.AddRange([0x61, (byte)bytes.Length]);
            }
            _data.AddRange(bytes);
            return this;
        }
    }
}
