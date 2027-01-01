namespace WPods.Service;

/// <summary>
/// When our own channels to AirPods (AAP, Hands-Free) may open. Right after connecting the AirPods read this PC's Device
/// ID (SDP) to learn whether it is an Apple device; <see cref="HostIdentity"/> says so. A channel opened before that is
/// sorted by what they remembered of the PC. If that was not an Apple device (one of their buds restarted, WPods was off
/// for a moment), they do not count it: they wait for the AAP channel they already have and hang up after 35 s. So ours
/// open once they have read the answer, which shows in their next SDP request.
/// </summary>
internal sealed partial class HciProxy
{
    // Measured: they ask up to 1 s after encryption and go on within 0.2 s after the answer. Without either the channels
    // open anyway, just later.
    private static readonly TimeSpan IdentityAskTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan IdentityReadTimeout = TimeSpan.FromSeconds(1);

    internal enum IdentityStep
    {
        NotAsked,
        Asked,
        Answered,
        /// <summary>They have read it, or the wait for that is over.</summary>
        Read,
    }

    // Opens our waiting channels on an encrypted link, now or once the AirPods have read the Device ID.
    private void OpenWaitingLocked(Link link)
    {
        if (!link.Encrypted)
        {
            return;
        }
        if (MultiDevice && link.AapDevice && link.Identity != IdentityStep.Read)
        {
            if (!link.IdentityAwaited)
            {
                link.IdentityAwaited = true;
                _ = EndIdentityWaitAsync(link, IdentityStep.Answered, IdentityAskTimeout);
            }
            return;
        }
        if (link.Aap is { RequestSent: false } ch)
        {
            ConnectLocked(ch);
        }
        if (link.Decline is { Step: DeclineStep.Waiting } decline)
        {
            ConnectDeclineLocked(link, decline);
        }
    }

    // The start of a packet from the AirPods on one of Windows' channels: watches their SDP requests for the Device ID.
    private void NoteIdentityRequestLocked(Link link, ushort cid, ReadOnlySpan<byte> sdp)
    {
        if (!MultiDevice || !link.AapDevice || link.Identity == IdentityStep.Read || cid < 0x0040
            || sdp.Length < 5 || sdp[0] is not (0x02 or 0x04 or 0x06))
        {
            return;
        }
        if (link.Identity == IdentityStep.Answered)
        {
            if (cid == link.IdentityCid)
            {
                IdentityReadLocked(link);
            }
        }
        // ServiceSearchAttributeRequest for PnP Information (service class 0x1200).
        else if (sdp[0] == 0x06 && sdp[5..].StartsWith<byte>([0x35, 0x03, 0x19, 0x12, 0x00]))
        {
            link.Identity = IdentityStep.Asked;
            link.IdentityCid = cid;
        }
    }

    private void IdentityAnsweredLocked(Link link)
    {
        if (link.Identity < IdentityStep.Answered)
        {
            link.Identity = IdentityStep.Answered;
            _ = EndIdentityWaitAsync(link, IdentityStep.Read, IdentityReadTimeout);
        }
    }

    private void IdentityReadLocked(Link link)
    {
        link.Identity = IdentityStep.Read;
        OpenWaitingLocked(link);
    }

    private async Task EndIdentityWaitAsync(Link link, IdentityStep next, TimeSpan wait)
    {
        await Task.Delay(wait).ConfigureAwait(false);
        lock (_gate)
        {
            if (link.Identity < next && _links.TryGetValue(link.Handle, out Link? now) && now == link)
            {
                Log.Info("aap", $"{link.Address:X12}: {(next == IdentityStep.Read ? "no further SDP request after the Device ID answer" : "the AirPods have not read the Device ID")} in {wait.TotalSeconds:0} s: not waiting any longer");
                IdentityReadLocked(link);
            }
        }
    }
}
