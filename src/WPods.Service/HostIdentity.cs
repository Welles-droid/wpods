using System.Buffers.Binary;

namespace WPods.Service;

/// <summary>
/// AirPods keep a second device connected only for hosts whose Device ID record names Apple. This changes the vendor in
/// Windows' own Device ID answer (SDP server response) in place; used on links to AirPods only. Lengths never change.
/// </summary>
internal static class HostIdentity
{
    private const ushort AppleVendor = 0x004C;
    private const ushort BluetoothSigSource = 0x0001;

    /// <summary>
    /// One transfer of HCI ACL packets; <paramref name="wanted"/> picks the links. The link of the changed answer and the
    /// replaced vendor, or null.
    /// </summary>
    public static (int Handle, ushort Vendor)? Rewrite(Span<byte> packets, Func<int, bool> wanted)
    {
        (int, ushort)? replaced = null;
        for (int at = 0; at + 4 <= packets.Length;)
        {
            ushort header = BinaryPrimitives.ReadUInt16LittleEndian(packets[at..]);
            int length = BinaryPrimitives.ReadUInt16LittleEndian(packets[(at + 2)..]);
            int end = Math.Min(packets.Length, at + 4 + length);
            if (((header >> 12) & 3) != 1 && wanted(header & 0x0FFF) && RewriteL2cap(packets[(at + 4)..end]) is { } vendor)
            {
                replaced = (header & 0x0FFF, vendor);
            }
            at += 4 + length;
        }
        return replaced;
    }

    // An unfragmented SDP ServiceAttributeResponse (0x05) or ServiceSearchAttributeResponse (0x07) on a dynamic channel.
    private static ushort? RewriteL2cap(Span<byte> pdu)
    {
        if (pdu.Length < 4 + 5 || BinaryPrimitives.ReadUInt16LittleEndian(pdu[2..]) < 0x0040
            || BinaryPrimitives.ReadUInt16LittleEndian(pdu) != pdu.Length - 4)
        {
            return null;
        }
        Span<byte> sdp = pdu[4..];
        if (sdp[0] is not (0x05 or 0x07) || BinaryPrimitives.ReadUInt16BigEndian(sdp[3..]) != sdp.Length - 5)
        {
            return null;
        }
        // Attributes 0x0201 VendorID and 0x0205 VendorIDSource, both uint16: 09 id id 09 value value.
        int vendor = sdp.IndexOf<byte>([0x09, 0x02, 0x01, 0x09]);
        int source = sdp.IndexOf<byte>([0x09, 0x02, 0x05, 0x09]);
        if (vendor < 0 || source < 0 || vendor + 6 > sdp.Length || source + 6 > sdp.Length)
        {
            return null;
        }
        ushort old = BinaryPrimitives.ReadUInt16BigEndian(sdp[(vendor + 4)..]);
        BinaryPrimitives.WriteUInt16BigEndian(sdp[(vendor + 4)..], AppleVendor);
        BinaryPrimitives.WriteUInt16BigEndian(sdp[(source + 4)..], BluetoothSigSource);
        return old;
    }
}
