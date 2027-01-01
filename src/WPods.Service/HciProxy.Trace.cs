using System.Buffers.Binary;

namespace WPods.Service;

/// <summary>
/// Records what this PC and the AirPods say to each other in the first <see cref="TraceMs"/> of a connection in the log,
/// to find what the AirPods wait for when they hang up after half a minute. Left out: audio, pairing (SMP) and the AAP
/// channel, which the app logs itself without its keys.
/// </summary>
internal sealed partial class HciProxy
{
    private const int TraceMs = 60_000;
    private const int TraceBytes = 260;

    // The inbound packet for Windows being read: its start, while its link is traced.
    private byte[]? _traceIn;
    private int _traceInHave;

    private bool Traces(Link link) =>
        MultiDevice && link.AapDevice && Environment.TickCount64 - link.OpenedAt < TraceMs;

    private void TraceInStartLocked(Link? link, ReadOnlySpan<byte> head, int total)
    {
        _traceIn = null;
        if (link is not null && Traces(link))
        {
            _traceIn = new byte[Math.Min(total, TraceBytes + 8)];
            _traceInHave = 0;
            TraceInAddLocked(head);
        }
    }

    private void TraceInAddLocked(ReadOnlySpan<byte> data)
    {
        if (_traceIn is { } buffer)
        {
            int n = Math.Min(data.Length, buffer.Length - _traceInHave);
            data[..n].CopyTo(buffer.AsSpan(_traceInHave));
            _traceInHave += n;
        }
    }

    private void TraceInEndLocked(Link link)
    {
        if (_traceIn is { } buffer && _traceInHave >= 4)
        {
            TraceLocked(link, "<-", (buffer[1] >> 4) & 3, buffer.AsSpan(4, _traceInHave - 4));
        }
        _traceIn = null;
    }

    /// <summary>One ACL payload; <paramref name="way"/>: "-&gt;" Windows, "=&gt;" WPods, "&lt;-" and "&lt;=" from the AirPods to them.</summary>
    private void TraceLocked(Link link, string way, int pb, ReadOnlySpan<byte> payload)
    {
        if (!Traces(link) || pb == 1 || payload.Length < 4)
        {
            return;
        }
        int length = BinaryPrimitives.ReadUInt16LittleEndian(payload);
        ushort cid = BinaryPrimitives.ReadUInt16LittleEndian(payload[2..]);
        if (cid is 0x0006 or 0x0007)
        {
            // Pairing: that it happens and which step, never its content.
            Log.Info("trace", $"+{Environment.TickCount64 - link.OpenedAt} {way} {cid:X4} {length}: pairing step 0x{(payload.Length > 4 ? payload[4] : 0):X2} (not logged)");
            return;
        }
        if ((link.Avdtp is { } a && a.MediaRemote != 0 && cid == a.MediaRemote)
            || (link.Aap is { } ch && (cid == ch.LocalCid || cid == ch.RemoteCid)))
        {
            return;
        }
        ReadOnlySpan<byte> data = payload[4..];
        bool cut = data.Length > TraceBytes || data.Length < length;
        Log.Info("trace", $"+{Environment.TickCount64 - link.OpenedAt} {way} {cid:X4} {length}: {Convert.ToHexString(data[..Math.Min(data.Length, TraceBytes)])}{(cut ? ".." : "")}");
    }
}
