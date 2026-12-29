using System.Runtime.InteropServices;
using WPods.Audio;
using WPods.Core;
using Timer = System.Threading.Timer;

namespace WPods.Nearby;

/// <summary>
/// Automatic switching (off by default): when this PC starts playing while a worn pair is connected to another device,
/// asks for that pair to be connected here. Never during a call on the other device (<see cref="NearbyService.FindSwitchTarget"/>).
/// The default output's level is read only while such a pair is nearby and no pair is attached, or while the
/// attached pair is also connected to a device that has it (<see cref="SmartRouter"/>).
/// </summary>
internal sealed partial class SmartSwitch
{
    private const int PollMs = 500;
    // About -66 dBFS: above the noise of an idle output, below quiet speech.
    private const float AudiblePeak = 0.0005f;
    private const int ClsctxAll = 0x17;
    private const int RenderFlow = 0; // eRender
    private const int ConsoleRole = 0; // eConsole
    private static readonly Guid MmDeviceEnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid MmDeviceEnumeratorInterface = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid AudioMeterInterface = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");

    private readonly SettingsStore _settings;
    private readonly ConnectionManager _connections;
    private readonly NearbyService _nearby;
    private readonly SmartRouter _router;
    private readonly Lock _lock = new();
    private readonly Timer _timer;
    private readonly PlaybackEdge _edge = new();
    // Under _lock.
    private bool _running;
    private bool _meterFailed;
    private bool _heard;
    private long _heardLogAt;

    public SmartSwitch(SettingsStore settings, ConnectionManager connections, NearbyService nearby, SmartRouter router)
    {
        _settings = settings;
        _connections = connections;
        _nearby = nearby;
        _router = router;
        router.Changed += Update;
        _timer = new Timer(static s => ((SmartSwitch)s!).OnTick(), this, Timeout.Infinite, Timeout.Infinite);
        nearby.NearbyChanged += Update;
        connections.DevicesChanged += Update;
        connections.Attached += _ => Update();
        connections.Detached += _ => Update();
    }

    /// <summary>Connect this pair now. Raised on a thread-pool thread.</summary>
    public event Action<ulong>? Requested;

    /// <summary>Starts or stops watching; call after the setting changed.</summary>
    public void Update()
    {
        bool run;
        lock (_lock)
        {
            // Read under the lock, so the last event decides. NearbyService never calls out holding its own lock.
            run = _settings.Ui.SmartSwitch
                && (_connections.ShownSession is null ? _nearby.AnyNearby : _router.CanTakeOver);
            if (run == _running)
            {
                return;
            }
            _running = run;
            _edge.Reset();
            if (run)
            {
                VoiceMeeter.SetNames(_connections.GetDevices().Select(static d => d.Name));
            }
            _timer.Change(run ? PollMs : Timeout.Infinite, Timeout.Infinite);
        }
        Log.Info("switch", run ? "watching for playback" : "not watching");
    }

    // One-shot timer, re-armed at the end: ticks never overlap.
    private void OnTick()
    {
        ulong target = 0;
        bool linked = false;
        lock (_lock)
        {
            if (!_running)
            {
                return;
            }
            int hr = ReadPeak(out float peak);
            if (hr < 0 != _meterFailed)
            {
                _meterFailed = hr < 0;
                Log.Info("switch", _meterFailed ? $"output level not readable: 0x{hr:X8}" : "output level readable again");
            }
            // Connected on both devices: nothing to reconnect, so a wrong guess costs less and 1 s is enough.
            linked = _router.CanTakeOver;
            float mixer = VoiceMeeter.Peak();
            bool audible = (hr >= 0 && peak > AudiblePeak) || mixer > AudiblePeak;
            long now = Environment.TickCount64;
            if (audible && !_heard && now >= _heardLogAt)
            {
                _heardLogAt = now + 5_000;
                Log.Info("switch", $"sound on this PC (Windows {peak:0.0000}, VoiceMeeter {mixer:0.0000}), {(_edge.Armed ? "counting" : "ignored: this PC was not quiet for 5 s before")}");
            }
            _heard = audible;
            bool started = _edge.Sample(audible, Environment.TickCount64, linked ? 2 : PlaybackEdge.StartSamples);
            linked &= started;
            if (started && !linked)
            {
                target = _nearby.FindSwitchTarget(_connections.LastUsed);
            }
            _timer.Change(PollMs, Timeout.Infinite);
        }
        if (linked)
        {
            _router.TakeOver();
        }
        if (target != 0)
        {
            Log.Info("switch", $"playback started: taking over {Mac.Format(target)}");
            _router.ClaimNext();
            Requested?.Invoke(target);
        }
    }

    /// <summary>The default output plays something right now.</summary>
    internal static bool IsAudible() => (ReadPeak(out float peak) >= 0 && peak > AudiblePeak) || VoiceMeeter.Peak() > AudiblePeak;

    // Opened on every read: the default output may have changed.
    private static unsafe int ReadPeak(out float peak)
    {
        peak = 0;
        void* enumerator = null;
        void* device = null;
        void* meter = null;
        try
        {
            int hr = CoCreateInstance(MmDeviceEnumeratorClass, null, ClsctxAll, MmDeviceEnumeratorInterface, &enumerator);
            if (hr < 0)
            {
                return hr;
            }
            // IMMDeviceEnumerator::GetDefaultAudioEndpoint
            hr = ((delegate* unmanaged<void*, int, int, void**, int>)Slot(enumerator, 4))(enumerator, RenderFlow, ConsoleRole, &device);
            if (hr < 0)
            {
                return hr;
            }
            Guid id = AudioMeterInterface;
            // IMMDevice::Activate
            hr = ((delegate* unmanaged<void*, Guid*, int, void*, void**, int>)Slot(device, 3))(device, &id, ClsctxAll, null, &meter);
            if (hr < 0)
            {
                return hr;
            }
            float value;
            // IAudioMeterInformation::GetPeakValue
            hr = ((delegate* unmanaged<void*, float*, int>)Slot(meter, 3))(meter, &value);
            peak = hr < 0 ? 0 : value;
            return hr;
        }
        finally
        {
            Release(meter);
            Release(device);
            Release(enumerator);
        }
    }

    private static unsafe void* Slot(void* instance, int slot) => (*(void***)instance)[slot];

    private static unsafe void Release(void* instance)
    {
        if (instance is not null)
        {
            ((delegate* unmanaged<void*, uint>)Slot(instance, 2))(instance);
        }
    }

    [LibraryImport("ole32.dll")]
    private static unsafe partial int CoCreateInstance(in Guid classId, void* outer, int context, in Guid interfaceId, void** instance);
}
