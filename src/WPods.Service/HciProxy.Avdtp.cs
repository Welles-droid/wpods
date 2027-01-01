using System.Buffers.Binary;

namespace WPods.Service;

/// <summary>
/// HD voice: AirPods do not take Windows' A2DP stream and our voice link at once (a voice link setup times out while
/// it streams). While our voice link is up, Windows' A2DP stream to the pair is held: suspended at the AirPods with our
/// own AVDTP SUSPEND, Windows' media packets dropped (their buffers reported completed), and Windows' own START and
/// SUSPEND answered here; afterwards the stream is started again if Windows still plays. The same hold restarts the
/// stream after the AirPods' mic stops.
/// </summary>
internal sealed partial class HciProxy
{
    private const ushort AvdtpPsm = 0x0019;
    private const byte AvdtpOpen = 0x06;
    private const byte AvdtpStart = 0x07;
    private const byte AvdtpClose = 0x08;
    private const byte AvdtpSuspend = 0x09;
    private const byte AvdtpSetConfiguration = 0x03;
    private static readonly TimeSpan AvdtpAnswerTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan StartRetryDelay = TimeSpan.FromSeconds(1);
    private const int MaxStartRetries = 4;
    // Busy with their other device, AirPods can take over a second to answer.
    private static readonly TimeSpan TakeOverAnswerTimeout = TimeSpan.FromSeconds(4);

    /// <summary>AirPods see an Apple Device ID, so they stay connected to a second device.</summary>
    public volatile bool MultiDevice;

    /// <summary>
    /// Windows' ACL OUT transfer: notes its AVDTP channels and stream state; true when it must not reach the radio (held
    /// media, or a START/SUSPEND answered here), in which case Windows gets it completed as sent.
    /// </summary>
    public bool FilterWindowsAcl(byte[] packets)
    {
        lock (_gate)
        {
            if (MultiDevice && HostIdentity.Rewrite(packets, h => _links.TryGetValue(h, out Link? l) && l.AapDevice) is { } answer)
            {
                Log.Info("hci", $"Device ID answer to the AirPods: vendor {answer.Vendor:X4} -> 004C");
                IdentityAnsweredLocked(_links[answer.Handle]);
            }
            bool drop = true;
            bool any = false;
            ForEachPacket(packets, (handle, pb, payload) =>
            {
                any = true;
                if (_links.TryGetValue(handle, out Link? traced))
                {
                    TraceLocked(traced, "->", pb, payload);
                }
                if (!_links.TryGetValue(handle, out Link? link) || !OnWindowsPacketLocked(link, pb, payload))
                {
                    drop = false;
                }
            });
            if (!any || !drop)
            {
                return false;
            }
            ForEachPacket(packets, (handle, _, _) => CompleteDroppedLocked(handle));
            return true;
        }
    }

    // True when the packet is dropped.
    private bool OnWindowsPacketLocked(Link link, int pb, ReadOnlySpan<byte> payload)
    {
        if (pb == 1)
        {
            return link.DroppingPdu;
        }
        link.DroppingPdu = false;
        if (payload.Length < 4)
        {
            return false;
        }
        ushort cid = BinaryPrimitives.ReadUInt16LittleEndian(payload[2..]);
        ReadOnlySpan<byte> data = payload[4..];
        if (cid == 0x0001)
        {
            NoteWindowsSignalingLocked(link, data);
            NoteWindowsRfcommLocked(link, data);
            return false;
        }
        if (link.Avdtp is not { } a)
        {
            return false;
        }
        if (cid == a.MediaRemote && link.A2dpHeld)
        {
            link.DroppingPdu = BinaryPrimitives.ReadUInt16LittleEndian(payload) + 4 > payload.Length;
            return true;
        }
        if (cid != a.SignalRemote || data.Length < 2 || (data[0] & 0x0F) != 0)
        {
            // Not a single-packet AVDTP command.
            return false;
        }
        byte label = (byte)(data[0] >> 4);
        byte signal = (byte)(data[1] & 0x3F);
        a.LastWindowsLabel = label;
        if (signal is AvdtpSetConfiguration or AvdtpOpen or AvdtpStart or AvdtpSuspend && data.Length >= 3)
        {
            a.Seid = (byte)(data[2] >> 2);
        }
        if (signal == AvdtpStart && link.A2dpAway)
        {
            // Windows starts playing anew: let it, the AirPods decide.
            Log.Info("a2dp", $"{link.Address:X12}: Windows starts its stream: hold ended");
            link.A2dpAway = false;
            link.A2dpHeld = false;
        }
        switch (signal)
        {
            case AvdtpStart:
                a.WindowsStreaming = true;
                if (link.A2dpHeld)
                {
                    AnswerWindowsLocked(link, a, label, signal);
                    return true;
                }
                a.Streaming = true;
                break;
            case AvdtpSuspend:
                a.WindowsStreaming = false;
                if (link.A2dpHeld)
                {
                    AnswerWindowsLocked(link, a, label, signal);
                    return true;
                }
                a.Streaming = false;
                break;
            case AvdtpClose:
                a.WindowsStreaming = false;
                a.Streaming = false;
                break;
        }
        return false;
    }

    // L2CAP Connection Request / Response from Windows: which channels carry AVDTP (signaling first, then media).
    private void NoteWindowsSignalingLocked(Link link, ReadOnlySpan<byte> sig)
    {
        for (int at = 0; at + 4 <= sig.Length;)
        {
            byte code = sig[at];
            byte id = sig[at + 1];
            int length = BinaryPrimitives.ReadUInt16LittleEndian(sig[(at + 2)..]);
            ReadOnlySpan<byte> d = sig.Slice(at + 4, Math.Min(length, sig.Length - at - 4));
            if (code == 0x02 && d.Length >= 4 && BinaryPrimitives.ReadUInt16LittleEndian(d) == AvdtpPsm)
            {
                link.AvdtpRequests[id] = BinaryPrimitives.ReadUInt16LittleEndian(d[2..]);
            }
            else if (code == 0x03 && d.Length >= 8 && BinaryPrimitives.ReadUInt16LittleEndian(d[4..]) == 0
                && link.AvdtpIncoming.Remove(BinaryPrimitives.ReadUInt16LittleEndian(d[2..])))
            {
                // Windows accepted the AirPods' AVDTP channel: DCID is Windows' end, SCID theirs.
                AddAvdtpChannel(link, BinaryPrimitives.ReadUInt16LittleEndian(d), BinaryPrimitives.ReadUInt16LittleEndian(d[2..]));
            }
            at += 4 + length;
        }
    }

    /// <summary>
    /// Inbound L2CAP signaling for Windows (each command in the start of the PDU): the AirPods' side of AVDTP channels.
    /// </summary>
    private void NoteInboundSignalingLocked(Link link, ReadOnlySpan<byte> sig)
    {
        for (int at = 0; at + 8 <= sig.Length;)
        {
            byte code = sig[at];
            byte id = sig[at + 1];
            int length = BinaryPrimitives.ReadUInt16LittleEndian(sig[(at + 2)..]);
            ReadOnlySpan<byte> d = sig.Slice(at + 4, Math.Min(length, sig.Length - at - 4));
            at += 4 + length;
            if (d.Length < 4)
            {
                continue;
            }
            if (code == 0x03 && d.Length >= 6 && link.AvdtpRequests.TryGetValue(id, out ushort local))
            {
                // Connection Response to Windows' request: DCID is the AirPods' end. A pending one (result 1) is
                // followed by the final one with the same identifier; a refused one opens no channel.
                ushort result = BinaryPrimitives.ReadUInt16LittleEndian(d[4..]);
                if (result != 1)
                {
                    link.AvdtpRequests.Remove(id);
                }
                if (result == 0)
                {
                    AddAvdtpChannel(link, local, BinaryPrimitives.ReadUInt16LittleEndian(d));
                }
            }
            else if (code == 0x02 && BinaryPrimitives.ReadUInt16LittleEndian(d) == AvdtpPsm)
            {
                link.AvdtpIncoming.Add(BinaryPrimitives.ReadUInt16LittleEndian(d[2..]));
            }
            else
            {
                NoteInboundRfcommLocked(link, code, id, d);
            }
        }
    }

    private void AddAvdtpChannel(Link link, ushort local, ushort remote)
    {
        if (link.Avdtp is not { } a || a.MediaRemote != 0)
        {
            // A new signaling channel starts a new stream session; no answer ends a restart of the old one any more.
            link.Avdtp = new AvdtpState { SignalLocal = local, SignalRemote = remote };
            if (link.A2dpAway)
            {
                link.A2dpAway = false;
                link.A2dpHeld = false;
            }
            EndA2dpRestartLocked(link);
            Log.Info("a2dp", $"{link.Address:X12}: AVDTP signaling 0x{local:X4}/0x{remote:X4}");
            return;
        }
        a.MediaRemote = remote;
        Log.Info("a2dp", $"{link.Address:X12}: AVDTP media 0x{local:X4}/0x{remote:X4}");
    }

    // An inbound AVDTP response to our own SUSPEND or START: never reaches Windows.
    // On two devices the AirPods suspend the stream of the one they stop playing. Windows would take that as the end of
    // its stream and send nothing more, even once they play it again, so it is answered here and Windows' audio is
    // dropped meanwhile. Their START (they come back on their own) then belongs here too.
    private bool IsPeerStreamCommandLocked(Link link, ushort cid, ReadOnlySpan<byte> l2data)
    {
        if (link.Avdtp is not { } a || cid != a.SignalLocal || l2data.Length < 2 || (l2data[0] & 0x0F) != 0)
        {
            return false;
        }
        byte signal = (byte)(l2data[1] & 0x3F);
        bool ours = link.A2dpAway
            ? signal is AvdtpSuspend or AvdtpStart
            : MultiDevice && signal == AvdtpSuspend && a.WindowsStreaming && a.Seid > 0 && !link.A2dpHeld;
        Log.Info("a2dp", $"{link.Address:X12}: AVDTP command 0x{signal:X2} from the AirPods, {(ours ? "answered here" : "for Windows")} (Windows streaming={a.WindowsStreaming})");
        return ours;
    }

    private void OnPeerStreamCommandLocked(Link link, AvdtpState a, ReadOnlySpan<byte> l2data)
    {
        byte signal = (byte)(l2data[1] & 0x3F);
        SendL2capLocked(link, a.SignalRemote, [(byte)((l2data[0] & 0xF0) | 0x02), signal]);
        bool away = signal == AvdtpSuspend;
        a.Streaming = !away;
        link.A2dpAway = away;
        link.A2dpHeld = away;
    }

    private static bool IsOwnAvdtpAnswer(Link link, ushort cid, ReadOnlySpan<byte> l2data) =>
        link.Avdtp is { OwnLabel: >= 0 } a && cid == a.SignalLocal && l2data.Length >= 2
        && l2data[0] >> 4 == a.OwnLabel && (l2data[0] & 0x03) is 0x02 or 0x03;

    private void OnOwnAvdtpAnswerLocked(Link link, ReadOnlySpan<byte> l2data)
    {
        AvdtpState a = link.Avdtp!;
        a.OwnLabel = -1;
        bool accepted = (l2data[0] & 0x03) == 0x02;
        byte signal = (byte)(l2data[1] & 0x3F);
        Log.Info("a2dp", $"{link.Address:X12}: our AVDTP {(signal == AvdtpSuspend ? "SUSPEND" : "START")} {(accepted ? "accepted" : $"rejected, error 0x{(l2data.Length > 2 ? l2data[2] : 0):X2}")}");
        if (signal == AvdtpSuspend)
        {
            // Refused during a restart: the AirPods had stopped the stream themselves, so it is started all the same.
            a.Streaming = !accepted && !link.A2dpRestart;
            ContinueVoiceAfterSuspendLocked(link);
            if (accepted && !link.A2dpHeld && a.WindowsStreaming)
            {
                // The voice link ended while our SUSPEND was on its way: Windows still plays.
                SendOwnAvdtpLocked(link, a, AvdtpStart);
            }
            EndA2dpRestartLocked(link);
        }
        else if (accepted)
        {
            a.StartRetries = 0;
            a.Streaming = true;
            EndA2dpAwayLocked(link, "START accepted");
        }
        else
        {
            _ = RetryStartAsync(link, a);
        }
    }

    /// <summary>
    /// Holds the pair's A2DP stream for a voice link: true when a SUSPEND went out and the voice link waits for its
    /// answer (<see cref="ContinueVoiceAfterSuspendLocked"/>), false when it may start at once.
    /// </summary>
    private bool HoldA2dpLocked(Link link)
    {
        link.A2dpHeld = true;
        if (link.Avdtp is not { Streaming: true, Seid: > 0 } a)
        {
            return false;
        }
        SendOwnAvdtpLocked(link, a, AvdtpSuspend);
        return true;
    }

    // Lets the stream play again after a voice link: started again at the AirPods if Windows still plays.
    private void ReleaseA2dpLocked(Link link)
    {
        if (!link.A2dpHeld || link.A2dpAway)
        {
            return;
        }
        link.A2dpHeld = false;
        if (link.Avdtp is { } a && a.WindowsStreaming && !a.Streaming && a.Seid > 0)
        {
            SendOwnAvdtpLocked(link, a, AvdtpStart);
        }
    }

    private void SendOwnAvdtpLocked(Link link, AvdtpState a, byte signal)
    {
        // A label Windows is unlikely to use next, so its answer is told apart from Windows' own.
        if (signal == AvdtpStart)
        {
            WakeLocked(link);
        }
        a.OwnLabel = (a.LastWindowsLabel + 8) & 0x0F;
        int sent = ++a.OwnSent;
        Log.Info("a2dp", $"{link.Address:X12}: our AVDTP {(signal == AvdtpSuspend ? "SUSPEND" : "START")} for SEID {a.Seid}");
        SendL2capLocked(link, a.SignalRemote, [(byte)(a.OwnLabel << 4), signal, (byte)(a.Seid << 2)]);
        _ = OwnAvdtpTimeoutAsync(link, a, signal, sent);
    }

    // No answer in time: the label is freed (else Windows' answer with it would be taken for ours). A SUSPEND counts as
    // done, so the stream is started again afterwards (a START to a stream that still plays is only refused).
    private async Task OwnAvdtpTimeoutAsync(Link link, AvdtpState a, byte signal, int sent)
    {
        await Task.Delay(signal == AvdtpStart && link.A2dpAway ? TakeOverAnswerTimeout : AvdtpAnswerTimeout).ConfigureAwait(false);
        lock (_gate)
        {
            if (link.Avdtp != a || a.OwnLabel < 0 || a.OwnSent != sent
                || !_links.TryGetValue(link.Handle, out Link? current) || current != link)
            {
                return;
            }
            Log.Warn("a2dp", $"{link.Address:X12}: no answer to our AVDTP {(signal == AvdtpSuspend ? "SUSPEND" : "START")}");
            a.OwnLabel = -1;
            if (signal == AvdtpSuspend)
            {
                a.Streaming = false;
                ContinueVoiceAfterSuspendLocked(link);
                EndA2dpRestartLocked(link);
            }
            else
            {
                // AirPods that started without a word drop the link after about 10 s without audio.
                bool away = link.A2dpAway;
                EndA2dpAwayLocked(link, "no answer");
                if (!away)
                {
                    _ = RetryStartAsync(link, a);
                }
            }
        }
    }

    // A restart of the stream that the AirPods refuse or do not answer would leave this PC silent: tried again while
    // Windows plays.
    private async Task RetryStartAsync(Link link, AvdtpState a)
    {
        await Task.Delay(StartRetryDelay).ConfigureAwait(false);
        lock (_gate)
        {
            if (link.Avdtp != a || a.Streaming || !a.WindowsStreaming || a.Seid == 0 || a.OwnLabel >= 0 || link.A2dpHeld
                || link.CallAudio || link.Voice is not null || !_links.TryGetValue(link.Handle, out Link? current) || current != link)
            {
                return;
            }
            if (a.StartRetries >= MaxStartRetries)
            {
                Log.Warn("a2dp", $"{link.Address:X12}: the stream did not start again after {MaxStartRetries} more tries");
                a.StartRetries = 0;
                return;
            }
            a.StartRetries++;
            Log.Info("a2dp", $"{link.Address:X12}: starting the stream again, try {a.StartRetries}");
            SendOwnAvdtpLocked(link, a, AvdtpStart);
        }
    }

    // Windows' audio goes to the AirPods again after they played their other device.
    private void EndA2dpAwayLocked(Link link, string why)
    {
        if (!link.A2dpAway)
        {
            return;
        }
        link.A2dpAway = false;
        link.A2dpHeld = false;
        link.TakingOver = false;
        if (link.Avdtp is { } a)
        {
            a.Streaming = true;
        }
        WakeLocked(link);
        Log.Info("a2dp", $"{link.Address:X12}: Windows' audio goes to the AirPods again ({why})");
    }

    // After their mic stream stops, AirPods can leave one bud silent until the A2DP stream starts again: it is suspended
    // and started again here while Windows plays (not for a call or voice link, which hold the stream themselves).
    private void RestartA2dpAfterMicLocked(Link link)
    {
        if (link.A2dpHeld || link.CallAudio || link.Voice is not null
            || link.Avdtp is not { Streaming: true, WindowsStreaming: true, Seid: > 0, OwnLabel: < 0 })
        {
            return;
        }
        Log.Info("a2dp", $"{link.Address:X12}: the mic stopped: restarting the stream");
        link.A2dpRestart = true;
        HoldA2dpLocked(link);
    }

    // The app takes the AirPods from their other device (AAP ownership 0x06 = 1): they play a stream that was already open
    // only once it starts again. After a pause, in which the other device lets go.
    // Mode_Change: AirPods that play their other device put this link into sniff mode, with contact about twice a second.
    private void OnModeChangeLocked(int handle, byte mode, int slots)
    {
        if (!_links.TryGetValue(handle, out Link? link) || !link.AapDevice)
        {
            return;
        }
        link.SniffSlots = mode == 0x02 ? slots : 0;
        Log.Info("hci", $"{link.Address:X12}: {(link.SniffSlots == 0 ? $"active (mode {mode})" : $"power saving, contact every {slots * 0.625:0} ms")}, playing this PC={link.Avdtp?.Streaming == true && !link.A2dpAway}");
        if (link.SniffSlots != 0 && link.Avdtp is { Streaming: true, WindowsStreaming: true } && !link.A2dpAway)
        {
            WakeLocked(link);
        }
    }

    // Windows wakes a link before its own START, but does not know of ours: audio over a link in sniff mode is only noise.
    private void WakeLocked(Link link)
    {
        long now = Environment.TickCount64;
        if (link.SniffSlots == 0 || now - link.WokenAt < 500)
        {
            return;
        }
        link.WokenAt = now;
        Log.Info("hci", $"{link.Address:X12}: waking the link");
        // Exit_Sniff_Mode.
        SendOwnCommandLocked([0x04, 0x08, 0x02, (byte)link.Handle, (byte)(link.Handle >> 8)]);
    }

    private static bool IsOwnership(ReadOnlySpan<byte> p, byte value) =>
        p.Length >= 8 && p[0] == 0x04 && p[2] == 0x04 && p[4] == 0x09 && p[5] == 0 && p[6] == 0x06 && p[7] == value;

    // The app gives the AirPods to their other device (ownership 0). They do not always suspend this PC's stream
    // themselves, and as long as it is open, even silent (a mixer never closes it), the other device cannot play.
    private void GiveUpA2dp(Link link)
    {
        lock (_gate)
        {
            link.TakingOver = false;
            if (!MultiDevice || link.A2dpHeld || link.CallAudio || link.Voice is not null
                || !_links.TryGetValue(link.Handle, out Link? current) || current != link
                || link.Avdtp is not { Streaming: true, WindowsStreaming: true, Seid: > 0, OwnLabel: < 0 } a)
            {
                return;
            }
            Log.Info("a2dp", $"{link.Address:X12}: given up: suspending the stream");
            link.A2dpAway = true;
            link.A2dpHeld = true;
            SendOwnAvdtpLocked(link, a, AvdtpSuspend);
        }
    }

    // Only the app takes the AirPods back: without it the stream must not stay held.
    private async Task ReleaseA2dpWithoutAppAsync(Link link)
    {
        await Task.Delay(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        lock (_gate)
        {
            if (link.A2dpAway && link.Aap is null && _links.TryGetValue(link.Handle, out Link? current) && current == link
                && link.Avdtp is { WindowsStreaming: true, OwnLabel: < 0 } a)
            {
                Log.Info("a2dp", $"{link.Address:X12}: the app is gone: starting the held stream");
                SendOwnAvdtpLocked(link, a, AvdtpStart);
            }
        }
    }

    private async Task RestartA2dpAfterTakeOverAsync(Link link)
    {
        lock (_gate)
        {
            link.TakingOver = true;
            WakeLocked(link);
        }
        await Task.Delay(300).ConfigureAwait(false);
        lock (_gate)
        {
            if (!link.TakingOver)
            {
                // Given up again meanwhile.
                return;
            }
            if (_links.TryGetValue(link.Handle, out Link? held) && held == link && link.A2dpAway
                && link.Avdtp is { WindowsStreaming: true, OwnLabel: < 0 } away)
            {
                Log.Info("a2dp", $"{link.Address:X12}: taken over: starting the held stream");
                SendOwnAvdtpLocked(link, away, AvdtpStart);
                return;
            }
            if (!_links.TryGetValue(link.Handle, out Link? current) || current != link || link.A2dpHeld || link.CallAudio
                || link.Voice is not null || link.Avdtp is not { WindowsStreaming: true, Seid: > 0, OwnLabel: < 0 } a)
            {
                Log.Info("a2dp", $"{link.Address:X12}: taken over: no open stream to restart");
                return;
            }
            Log.Info("a2dp", $"{link.Address:X12}: taken over: restarting the stream (streaming={a.Streaming})");
            a.Streaming = true;
            link.A2dpRestart = true;
            HoldA2dpLocked(link);
        }
    }

    private void EndA2dpRestartLocked(Link link)
    {
        if (link.A2dpRestart)
        {
            link.A2dpRestart = false;
            ReleaseA2dpLocked(link);
        }
    }

    // Answers Windows' START or SUSPEND as accepted while the stream is held.
    private void AnswerWindowsLocked(Link link, AvdtpState a, byte label, byte signal)
    {
        Log.Info("a2dp", $"{link.Address:X12}: Windows' AVDTP {(signal == AvdtpStart ? "START" : "SUSPEND")} answered here (stream held for the voice link)");
        var frame = new byte[4 + 4 + 2];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)(link.Handle | (0b10 << 12)));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2), 4 + 2);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6), a.SignalLocal);
        frame[8] = (byte)((label << 4) | 0x02);
        frame[9] = signal;
        _aclOut.Add(frame);
        _aclOut.End();
    }

    // Windows counts every ACL packet it sends until the controller reports it completed: a dropped one is reported here.
    private void CompleteDroppedLocked(int handle)
    {
        if (!_links.TryGetValue(handle, out Link? link) || !Counted(link))
        {
            return;
        }
        byte[] e = [0x13, 5, 1, (byte)handle, (byte)(handle >> 8), 1, 0];
        _eventsOut.Add(e);
        _eventsOut.End();
    }

    /// <summary>Windows' view and the AirPods' real state of the A2DP stream on one link.</summary>
    internal sealed class AvdtpState
    {
        public ushort SignalLocal;
        public ushort SignalRemote;
        public ushort MediaRemote;
        /// <summary>ACP SEID of the stream (the AirPods' sink endpoint).</summary>
        public byte Seid;
        /// <summary>The AirPods stream (Windows' START went through, or ours was accepted).</summary>
        public bool Streaming;
        /// <summary>Windows believes it streams (its START answered, by the AirPods or here).</summary>
        public bool WindowsStreaming;
        public int LastWindowsLabel;
        /// <summary>Transaction label of our command waiting for its answer, -1 when none.</summary>
        public int OwnLabel = -1;
        /// <summary>Our commands sent so far, so a timeout only acts for the command it was started for.</summary>
        public int OwnSent;
        public int StartRetries;
    }
}
