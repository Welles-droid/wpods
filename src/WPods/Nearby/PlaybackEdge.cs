namespace WPods.Nearby;

/// <summary>
/// Turns output level samples into "playback started". Only a start counts: after one, or at the beginning, the PC must
/// be quiet for <see cref="QuietMs"/> first. So sound that was already playing when another device took the AirPods never
/// takes them back, and a short notification sound is ignored.
/// </summary>
internal sealed class PlaybackEdge
{
    internal const long QuietMs = 5_000;
    // Samples with sound, one per SmartSwitch.PollMs; a silent sample takes one back.
    internal const int StartSamples = 4;

    private long? _quietSince;
    private bool _armed;
    private int _loud;

    /// <summary>It was quiet long enough: the next start counts.</summary>
    public bool Armed => _armed;

    /// <summary>True once per start.</summary>
    public bool Sample(bool audible, long now, int startSamples = StartSamples)
    {
        if (audible)
        {
            _quietSince = null;
            if (!_armed || ++_loud < startSamples)
            {
                return false;
            }
            Reset();
            return true;
        }
        _loud = Math.Max(0, _loud - 1);
        _quietSince ??= now;
        _armed |= now - _quietSince >= QuietMs;
        return false;
    }

    public void Reset()
    {
        _quietSince = null;
        _armed = false;
        _loud = 0;
    }
}
