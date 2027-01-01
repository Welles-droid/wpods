using System.Buffers.Binary;

namespace WPods.Service;

/// <summary>
/// The ATT channel (L2CAP PSM 0x1F) AirPods open to a host with an Apple Device ID. Windows has no such service, but
/// answers "pending" and refuses only 15 s later; the AirPods try twice, hold back their settings report meanwhile and
/// mostly hang up before they are done. So the channel is accepted here. The server behind it has no attributes, but
/// answers every request at once: an unanswered one blocks the AirPods for the 30 s ATT transaction timeout.
/// </summary>
internal sealed partial class HciProxy
{
    private const ushort AttPsm = 0x001F;
    private const ushort AttMtu = 512;

    private const byte AttErrorInvalidHandle = 0x01;
    private const byte AttErrorNotSupported = 0x06;
    private const byte AttErrorNotFound = 0x0A;

    /// <summary>What a request for the channel gets: accepted, refused at once, or left to Windows.</summary>
    internal enum AttAnswer
    {
        Windows,
        Accept,
        Refuse,
    }

    public volatile AttAnswer AttMode = AttAnswer.Accept;

    private bool TakesAttLocked(Link link, ReadOnlySpan<byte> sig) =>
        MultiDevice && link.AapDevice && AttMode != AttAnswer.Windows
        && sig.Length >= 8 && BinaryPrimitives.ReadUInt16LittleEndian(sig[4..]) == AttPsm;

    private void OnAttRequestLocked(Link link, byte id, ReadOnlySpan<byte> d)
    {
        ushort theirs = BinaryPrimitives.ReadUInt16LittleEndian(d[2..]);
        if (AttMode == AttAnswer.Refuse)
        {
            Log.Info("att", $"{link.Address:X12}: the AirPods' channel refused");
            SendCommandLocked(link, 0x03, id, [0, 0, (byte)theirs, (byte)(theirs >> 8), 0x02, 0x00, 0, 0]);
            return;
        }
        var bearer = new AttBearer(NextCidLocked(), theirs);
        link.Att = bearer;
        Log.Info("att", $"{link.Address:X12}: the AirPods' channel accepted (local 0x{bearer.LocalCid:X4}, remote 0x{theirs:X4})");
        SendCommandLocked(link, 0x03, id, [(byte)bearer.LocalCid, (byte)(bearer.LocalCid >> 8), (byte)theirs, (byte)(theirs >> 8), 0, 0, 0, 0]);
        SignalLocked(link, null, 0x04, [(byte)theirs, (byte)(theirs >> 8), 0, 0, 0x01, 2, unchecked((byte)AttMtu), AttMtu >> 8], bearer.LocalCid);
    }

    private void CloseAttLocked(Link link, AttBearer bearer, byte id)
    {
        SendCommandLocked(link, 0x07, id, Cids(bearer.LocalCid, bearer.RemoteCid));
        link.Att = null;
        Log.Info("att", $"{link.Address:X12}: channel closed by the AirPods after {bearer.Requests} requests");
    }

    private void OnAttDataLocked(Link link, AttBearer bearer, ReadOnlySpan<byte> pdu)
    {
        if (pdu.Length == 0)
        {
            return;
        }
        bearer.Requests++;
        byte[]? answer = AnswerAtt(pdu);
        Log.Info("att", $"{link.Address:X12}: {Convert.ToHexString(pdu[..Math.Min(pdu.Length, 64)])} -> {(answer is null ? "no answer needed" : Convert.ToHexString(answer))}");
        if (answer is not null)
        {
            SendL2capLocked(link, bearer.RemoteCid, answer);
        }
    }

    /// <summary>The answer of a server without attributes; null for what needs none (responses, commands, notifications).</summary>
    internal static byte[]? AnswerAtt(ReadOnlySpan<byte> pdu)
    {
        byte opcode = pdu[0];
        ushort handle = pdu.Length >= 3 ? BinaryPrimitives.ReadUInt16LittleEndian(pdu[1..]) : (ushort)0;
        return opcode switch
        {
            // Exchange MTU.
            0x02 => [0x03, unchecked((byte)AttMtu), AttMtu >> 8],
            // Find Information, Find By Type Value, Read By Type, Read By Group Type.
            0x04 or 0x06 or 0x08 or 0x10 => Error(AttErrorNotFound),
            // Read, Read Blob, Write, Prepare Write.
            0x0A or 0x0C or 0x12 or 0x16 => Error(AttErrorInvalidHandle),
            // Read Multiple, Execute Write, Read Multiple Variable.
            0x0E or 0x18 or 0x20 => Error(AttErrorNotSupported, 0),
            // Handle Value Indication and Multiple Handle Value Notification: confirmed, ignored.
            0x1D => [0x1E],
            0x01 or 0x03 or 0x05 or 0x07 or 0x09 or 0x0B or 0x0D or 0x0F or 0x11 or 0x13 or 0x17 or 0x19 or 0x1B or 0x1E or 0x21 or 0x23 => null,
            // Commands (bit 6) get no answer, an unknown request does.
            _ => (opcode & 0x40) != 0 ? null : Error(AttErrorNotSupported, 0),
        };

        byte[] Error(byte code, int about = -1)
        {
            ushort h = about < 0 ? handle : (ushort)about;
            return [0x01, opcode, (byte)h, (byte)(h >> 8), code];
        }
    }

    /// <summary>One ATT channel the AirPods opened.</summary>
    internal sealed class AttBearer(ushort localCid, ushort remoteCid)
    {
        public ushort LocalCid { get; } = localCid;
        public ushort RemoteCid { get; } = remoteCid;
        public int Requests;
    }
}
