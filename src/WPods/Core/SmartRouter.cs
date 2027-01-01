using System.Runtime.InteropServices;
using WPods.Audio;
using WPods.Nearby;

namespace WPods.Core;

/// <summary>
/// Automatic switching while the AirPods are connected to this PC and another device at once (<see cref="HostIdentity"/>
/// in the service makes them allow it): tracks who has them, takes them over without reconnecting, and gives them up
/// (pausing this PC's media) when the other device takes them or starts playing.
/// </summary>
internal sealed partial class SmartRouter
{
    private const long ClaimMs = 15_000;
    private const long TakeOverSettleMs = 2_500;
    private const int ResumeMs = 20_000;

    // HCI "low resources": the AirPods made room for another device. They hold two, and with this PC there first and
    // alone they let it go as soon as a second one connects; joining as the second it stays.
    private const byte MadeRoom = 0x14;
    // The other device needs about 2 s to connect. At most this many returns in a row, so this PC never fights two others.
    private const int ReturnDelayMs = 4_000;
    private const int ReturnWindowMs = 120_000;
    private const int MaxReturns = 2;

    private readonly ConnectionManager _connections;
    private readonly SettingsStore _settings;
    private readonly LowLatencyKeepAlive _keepAlive;
    private readonly Lock _lock = new();
    // Under _lock.
    // Audio source kinds: 0x01 call, 0x20 mic.
    private const byte MicKinds = 0x21;

    private AapSession? _session;
    private List<ulong> _others = [];
    private List<ulong> _ready = [];
    private long _tookOverAt;
    private ulong _self;
    private bool _owns = true;
    // The AirPods confirmed the ownership to this PC; _owns alone can be an assumption.
    private bool _ownsReported;
    private ulong _sourceAddress;
    private byte _sourceKind;
    private long _attachedAt;
    private int _takeOvers;
    private int _returns;
    private long _returnedAt;
    private string _otherName = "";
    private long _pausedAt;
    private int _giveUps;
    private long _otherHeardAt;
    // Environment.TickCount64 until which a connect started by playback claims the AirPods; 0 = none.
    private long _claimUntil;
    // The same for coming back while this PC plays, but only if the other device says it plays nothing.
    private long _playOnUntil;

    public SmartRouter(SettingsStore settings, ConnectionManager connections, LowLatencyKeepAlive keepAlive)
    {
        _connections = connections;
        _settings = settings;
        _keepAlive = keepAlive;
        connections.Attached += OnAttached;
        connections.Detached += OnDetached;
    }

    /// <summary>
    /// The AirPods let this PC go to make room for another device: connect again, as their second device. Not on the UI
    /// thread.
    /// </summary>
    public event Action<ulong>? Returning;

    /// <summary><see cref="CanTakeOver"/> may have changed. Raised on the read loop; handlers must not block.</summary>
    public event Action? Changed;

    /// <summary>The AirPods moved to another device (its name, "" when unknown) or here (null). Not on the UI thread.</summary>
    public event Action<ulong, string?>? Moved;

    /// <summary>The AirPods are connected here but another device has them.</summary>
    public bool CanTakeOver
    {
        get
        {
            lock (_lock)
            {
                return _session is not null && _others.Count > 0 && !_owns;
            }
        }
    }

    /// <summary>The AirPods play another device right now.</summary>
    public bool OtherPlays
    {
        get
        {
            lock (_lock)
            {
                return _sourceKind != 0 && _others.Contains(_sourceAddress);
            }
        }
    }

    /// <summary>This PC is playing and about to connect: take the AirPods as soon as they are.</summary>
    public void ClaimNext()
    {
        lock (_lock)
        {
            _claimUntil = Environment.TickCount64 + ClaimMs;
        }
    }

    /// <summary>
    /// Takes the AirPods from the other device unless it is in a call. <paramref name="takeBack"/>: the user undoes the
    /// other device's takeover, what it paused here plays on. False = nothing done.
    /// </summary>
    public bool TakeOver(bool takeBack = false)
    {
        AapSession session;
        ulong[] others;
        ulong self;
        lock (_lock)
        {
            if (_session is null || _others.Count == 0 || _owns)
            {
                return false;
            }
            if (_sourceAddress != _self && (_sourceKind & 1) != 0)
            {
                Log.Info("route", "not taking over: call on the other device");
                return false;
            }
            session = _session;
            others = [.. _others];
            self = _self;
            _owns = true;
            _tookOverAt = Environment.TickCount64;
            _takeOvers++;
        }
        Log.Info("route", "taking over without reconnecting");
        _keepAlive.Suspend(false);
        List<byte[]> packets = [SmartRouting.Owns(true)];
        foreach (ulong other in others)
        {
            packets.Add(SmartRouting.MediaInfo(other, self, Environment.MachineName, playing: true));
            if (takeBack)
            {
                packets.Add(SmartRouting.TakeBack(other));
            }
            else
            {
                packets.Add(SmartRouting.ShowMoved(other));
                packets.Add(SmartRouting.Hijack(other));
            }
        }
        Send(session, packets);
        _ = CheckPlayingAsync(session);
        if (takeBack)
        {
            _ = ResumeAsync();
        }
        Changed?.Invoke();
        Moved?.Invoke(session.Address, null);
        return true;
    }

    // Once the stream runs again: plays on what GiveUp paused, if that was not long ago.
    private async Task ResumeAsync()
    {
        await Task.Delay(1000).ConfigureAwait(false);
        if (Environment.TickCount64 - Interlocked.Exchange(ref _pausedAt, 0) < ResumeMs)
        {
            Log.Info("route", $"resumed {wpn_media_resume_paused()} session(s) on this PC");
        }
    }

    // Sending the ownership again makes the service restart the audio stream once more.
    private async Task CheckPlayingAsync(AapSession session)
    {
        for (int i = 0; i < 2; i++)
        {
            await Task.Delay(1500).ConfigureAwait(false);
            lock (_lock)
            {
                if (_session != session || !_owns)
                {
                    return;
                }
                if (_sourceAddress == _self && _sourceKind != 0)
                {
                    Log.Info("route", "the AirPods play this PC");
                    return;
                }
            }
            Log.Warn("route", "taken over, but the AirPods do not play this PC yet: again");
            await session.WriteAsync(SmartRouting.Owns(true)).ConfigureAwait(false);
        }
    }

    private void OnAttached(AapSession session)
    {
        lock (_lock)
        {
            _session = session;
            _others = [];
            _self = LocalAddress();
            _owns = true;
            _ownsReported = false;
            _sourceAddress = 0;
            _sourceKind = 0;
            _attachedAt = Environment.TickCount64;
            _ready = [];
            _tookOverAt = 0;
            _takeOvers = 0;
            _giveUps = 0;
            _otherHeardAt = 0;
        }
        if (_settings.Ui.SmartSwitch)
        {
            // Quiet until the connected devices are known: connecting alone must not take them from the other device.
            _keepAlive.Suspend(true);
        }
        session.PacketReceived += OnPacket;
        session.HeartRateStarting += OnHeartRateStarting;
        Log.Info("route", $"this PC is {Mac.Format(_self)}");
    }

    // With two devices the AirPods open their sensors only to the one that owns them, and report it once they do. Playing
    // is not enough: a PC that connected second can play without being the owner.
    private void OnHeartRateStarting()
    {
        AapSession? session;
        lock (_lock)
        {
            bool other = _sourceKind != 0 && _others.Contains(_sourceAddress);
            // The claim restarts this PC's stream, which the AirPods refuse while their mic is on. Tried again with the next attempt.
            bool mic = _sourceAddress == _self && (_sourceKind & MicKinds) != 0;
            if (_others.Count == 0 || _ownsReported || other || mic)
            {
                if (!_ownsReported && (other || mic))
                {
                    Log.Info("route", $"heart rate: not claiming the sensors now, {(other ? "the other device plays" : "the mic is on")}");
                }
                return;
            }
            session = _session;
            _owns = true;
        }
        if (session is null)
        {
            return;
        }
        Log.Info("route", "heart rate: claiming the ownership for the sensors");
        Send(session, [SmartRouting.Owns(true)]);
        _keepAlive.Suspend(false);
        Changed?.Invoke();
    }

    private void OnDetached(AapSession session)
    {
        session.PacketReceived -= OnPacket;
        session.HeartRateStarting -= OnHeartRateStarting;
        lock (_lock)
        {
            if (_session == session)
            {
                long now = Environment.TickCount64;
                string heard = _otherHeardAt == 0 ? "never" : $"{(now - _otherHeardAt) / 1000.0:0.0} s ago";
                Log.Info("route", $"session summary: {(now - _attachedAt) / 1000.0:0.0} s, other devices={_others.Count}, owned={_owns}, source={Mac.Format(_sourceAddress)} kind {_sourceKind}, last message from the other device={heard}, taken over {_takeOvers}x, given up {_giveUps}x, worn={session.State.PrimaryEar}/{session.State.SecondaryEar}");
                _session = null;
                _others = [];
            }
        }
        _keepAlive.Suspend(false);
        Changed?.Invoke();
    }

    /// <summary>The link to <paramref name="address"/> closed with this HCI reason, also before a session was open.</summary>
    public void OnLinkClosed(ulong address, byte reason)
    {
        if (reason != MadeRoom || !_settings.Ui.SmartSwitch)
        {
            return;
        }
        int returns;
        lock (_lock)
        {
            long now = Environment.TickCount64;
            _returns = _returnedAt != 0 && now - _returnedAt < ReturnWindowMs ? _returns + 1 : 1;
            _returnedAt = now;
            returns = _returns;
        }
        if (returns > MaxReturns)
        {
            Log.Info("route", "the AirPods made room for another device again: staying away");
            return;
        }
        _ = ReturnAsync(address, returns);
    }

    private async Task ReturnAsync(ulong address, int returns)
    {
        await Task.Delay(ReturnDelayMs).ConfigureAwait(false);
        if (!_settings.Ui.SmartSwitch || _connections.ShownSession is not null
            || _connections.GetDevices().Find(d => d.Address == address) is not { LinkUp: false, Idle: not IdleReason.UserDisconnected })
        {
            return;
        }
        bool playing = SmartSwitch.IsAudible();
        lock (_lock)
        {
            _playOnUntil = playing ? Environment.TickCount64 + ClaimMs : 0;
        }
        Log.Info("route", $"the AirPods made room for another device: connecting again as the second one ({returns}/{MaxReturns}), {(playing ? "this PC plays" : "nothing plays here")}");
        Returning?.Invoke(address);
    }

    private void OnPacket(ReadOnlySpan<byte> p)
    {
        if (p.Length < 8 || p[4] is not (0x2E or 0x0E or 0x11 or 0x09) || !_settings.Ui.SmartSwitch)
        {
            return;
        }
        if (SmartRouting.ConnectedDevices(p) is { } devices)
        {
            OnDevices(devices, SmartRouting.ReadyDevices(p));
        }
        else if (SmartRouting.AudioSource(p) is { } source)
        {
            bool taken;
            bool started;
            lock (_lock)
            {
                _sourceAddress = source.Address;
                _sourceKind = source.Kind;
                taken = source.Kind != 0 && _others.Contains(source.Address);
                // The AirPods already play this PC. Windows also opens its stream in silence after connecting: not counted.
                started = source.Kind != 0 && source.Address == _self && !_owns && SmartSwitch.IsAudible();
                _owns |= started;
            }
            if (started)
            {
                Log.Info("route", "the AirPods play this PC");
                _keepAlive.Suspend(false);
                Changed?.Invoke();
                Moved?.Invoke(_session?.Address ?? 0, null);
            }
            if (taken)
            {
                GiveUp($"{Mac.Format(source.Address)} plays (kind {source.Kind})");
            }
        }
        else if (p[4] == 0x11)
        {
            lock (_lock)
            {
                _otherHeardAt = Environment.TickCount64;
            }
            if (SmartRouting.DeviceName(p) is { Length: > 0 } name)
            {
                Volatile.Write(ref _otherName, name);
            }
            Log.Info("route", $"other device says: {SmartRouting.Describe(p)}");
            if (!SmartRouting.IsHijack(p))
            {
                bool blocked;
                bool playOn = false;
                lock (_lock)
                {
                    // Not what it sent before it noticed this PC's takeover.
                    blocked = SmartRouting.IsPlaying(p) && _sourceAddress == _self && Environment.TickCount64 - _tookOverAt > TakeOverSettleMs;
                    if (_playOnUntil != 0 && SmartRouting.SaysWhetherItPlays(p))
                    {
                        playOn = !SmartRouting.IsPlaying(p) && Environment.TickCount64 < _playOnUntil;
                        _playOnUntil = 0;
                    }
                }
                if (playOn)
                {
                    Log.Info("route", "back again, and the other device plays nothing: this PC plays on");
                    TakeOver();
                }
                if (blocked)
                {
                    GiveUp("the other device started playing", asked: true);
                }
                return;
            }
            GiveUp("the other device asked for the AirPods", asked: true);
        }
        else if (p[4] == 0x09 && p[6] == Aap.OwnsConnectionId)
        {
            Log.Info("route", $"AirPods report ownership {p[7]}");
            lock (_lock)
            {
                _ownsReported = p[7] != 0;
            }
            if (p[7] == 0)
            {
                GiveUp("AirPods report another owner");
            }
        }
    }

    private void OnDevices(List<ulong> devices, List<ulong> ready)
    {
        List<ulong> added;
        List<ulong> introduce;
        AapSession? session;
        ulong self;
        bool owns;
        bool claim;
        bool alone;
        lock (_lock)
        {
            self = _self;
            List<ulong> others = devices.FindAll(d => d != self);
            added = others.FindAll(d => !_others.Contains(d));
            // One that was not ready for messages yet missed the introduction: AirPods then tend to hang up.
            introduce = others.FindAll(d => added.Contains(d) || (ready.Contains(d) && !_ready.Contains(d)));
            _ready = ready;
            _others = others;
            session = _session;
            // Alone again: nobody else can have them.
            alone = others.Count == 0 && !_owns;
            _owns |= alone;
            // Another device was there first: it keeps them until this PC plays.
            _owns &= others.Count == 0 || added.Count < others.Count || (_sourceAddress == self && _sourceKind != 0);
            owns = _owns;
            claim = others.Count > 0 && Environment.TickCount64 < _claimUntil;
            _claimUntil = others.Count > 0 ? 0 : _claimUntil;
        }
        Log.Info("route", $"connected devices: {string.Join(", ", devices.Select(Mac.Format))}");
        if (session is not null && self != 0 && introduce.Count > 0)
        {
            Log.Info("route", $"introducing this PC to {string.Join(", ", introduce.Select(d => $"{Mac.Format(d)}{(ready.Contains(d) ? "" : " (not ready yet)")}"))}");
            List<byte[]> packets = [];
            foreach (ulong other in introduce)
            {
                packets.Add(SmartRouting.MediaInfo(other, self, Environment.MachineName, playing: false));
                packets.Add(SmartRouting.NewDevice(other, self, Environment.MachineName));
            }
            Send(session, packets);
        }
        if (alone && session is not null)
        {
            // Starts the stream the service held for the other device.
            Log.Info("route", "the other device is gone: the AirPods are this PC's again");
            Send(session, [SmartRouting.Owns(true)]);
        }
        if (owns)
        {
            _keepAlive.Suspend(false);
        }
        Changed?.Invoke();
        if (claim)
        {
            TakeOver();
        }
    }

    private void GiveUp(string why, bool asked = false)
    {
        AapSession? session;
        lock (_lock)
        {
            if (_others.Count == 0)
            {
                return;
            }
            if (!_owns)
            {
                if (_session is { } again && asked)
                {
                    // It cannot play yet: answered again, which also makes sure this PC's stream is suspended.
                    Log.Info("route", $"already given up, answering again: {why}");
                    Send(again, [SmartRouting.Owns(false)]);
                }
                return;
            }
            _owns = false;
            _ownsReported = false;
            _giveUps++;
            session = _session;
        }
        if (session is null)
        {
            return;
        }
        Log.Info("route", $"giving up the AirPods: {why}");
        // The inaudible keep-alive sound would keep this PC's stream open against the other device.
        _keepAlive.Suspend(true);
        Send(session, [SmartRouting.Owns(false)]);
        ulong address = session.Address;
        _ = PauseIfPlayingAsync(address);
        Changed?.Invoke();
        Moved?.Invoke(session.Address, Volatile.Read(ref _otherName));
    }

    // Players that share an account (Spotify) stop here by themselves when the other device starts, and a pause sent then
    // would reach the other device: only what still sounds after a moment is paused.
    private async Task PauseIfPlayingAsync(ulong address)
    {
        await Task.Delay(1500).ConfigureAwait(false);
        lock (_lock)
        {
            if (_owns || _session?.Address != address)
            {
                return;
            }
        }
        if (DefaultOutputWatcher.wpn_audio_is_default_output(address) != 1 && !VoiceMeeter.PlaysOnAirPods)
        {
            Log.Info("route", "not pausing: this PC's sound does not go to the AirPods");
            return;
        }
        int audible = 0;
        for (int i = 0; i < 5; i++)
        {
            audible += SmartSwitch.IsAudible() ? 1 : 0;
            await Task.Delay(100).ConfigureAwait(false);
        }
        if (audible < 2)
        {
            Log.Info("route", "nothing plays on this PC any more, nothing to pause");
            return;
        }
        int paused = wpn_media_pause_all();
        Log.Info("route", $"paused {paused} session(s) on this PC");
        if (paused > 0)
        {
            long at = Environment.TickCount64;
            Volatile.Write(ref _pausedAt, at);
            _ = ForgetAsync(at);
        }
    }

    // Not taken back in time: the user moved on, a bud put back later must not resume it.
    private async Task ForgetAsync(long pausedAt)
    {
        await Task.Delay(ResumeMs).ConfigureAwait(false);
        if (Interlocked.CompareExchange(ref _pausedAt, 0, pausedAt) == pausedAt)
        {
            wpn_media_forget();
        }
    }

    private static void Send(AapSession session, List<byte[]> packets) => _ = Task.Run(async () =>
    {
        foreach (byte[] packet in packets)
        {
            if (!await session.WriteAsync(packet).ConfigureAwait(false))
            {
                return;
            }
        }
    });

    private static unsafe ulong LocalAddress()
    {
        uint size = sizeof(uint);
        nint find = BluetoothFindFirstRadio(&size, out nint radio);
        if (find == 0)
        {
            return 0;
        }
        BluetoothFindRadioClose(find);
        try
        {
            // BLUETOOTH_RADIO_INFO: dwSize, padding, address (8), name (248 chars), class, subversion, manufacturer.
            byte* info = stackalloc byte[520];
            *(uint*)info = 520;
            return BluetoothGetRadioInfo(radio, info) == 0 ? *(ulong*)(info + 8) & 0xFFFF_FFFF_FFFF : 0;
        }
        finally
        {
            CloseHandle(radio);
        }
    }

    [LibraryImport("bthprops.cpl", SetLastError = true)]
    private static unsafe partial nint BluetoothFindFirstRadio(uint* parameters, out nint radio);

    [LibraryImport("bthprops.cpl")]
    private static partial int BluetoothFindRadioClose(nint find);

    [LibraryImport("bthprops.cpl")]
    private static unsafe partial uint BluetoothGetRadioInfo(nint radio, void* info);

    [LibraryImport("kernel32.dll")]
    private static partial int CloseHandle(nint handle);

    [LibraryImport("wpods_native.dll")]
    private static partial int wpn_media_pause_all();

    [LibraryImport("wpods_native.dll")]
    private static partial int wpn_media_resume_paused();

    [LibraryImport("wpods_native.dll")]
    private static partial void wpn_media_forget();
}
