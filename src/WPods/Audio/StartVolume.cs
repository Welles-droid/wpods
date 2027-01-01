using System.Runtime.InteropServices;
using WPods.Core;

namespace WPods.Audio;

/// <summary>
/// Sets the Windows volume of the AirPods to a fixed level and unmutes them when they connect or come over from another
/// device. Otherwise they bring the other device's volume along, which can even arrive as 0 (muted). Off by default.
/// </summary>
internal sealed partial class StartVolume
{
    public const int DefaultPercent = 70;

    private const int TickMs = 500;
    // The AirPods report their volume some time after connecting: watched this long, and corrected.
    private const int WatchMs = 6_000;
    private const float Tolerance = 0.015f;
    private const int ClsctxAll = 0x17;

    private static readonly Guid MmDeviceEnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid MmDeviceEnumeratorInterface = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid AudioEndpointVolumeInterface = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    private readonly SettingsStore _settings;
    private readonly ConnectionManager _connections;
    private readonly Mixer _mixer;
    private readonly SmartRouter _router;
    private int _generation;

    public StartVolume(SettingsStore settings, ConnectionManager connections, Mixer mixer, SmartRouter router)
    {
        _settings = settings;
        _connections = connections;
        _mixer = mixer;
        _router = router;
        connections.Attached += session => Begin(session.Address, "connected");
        router.Moved += (address, other) =>
        {
            if (other is null)
            {
                Begin(address, "moved here");
            }
        };
    }

    private void Begin(ulong address, string why)
    {
        if (_settings.Ui.ConnectVolume is { } percent)
        {
            int generation = Interlocked.Increment(ref _generation);
            _ = WatchAsync(address, Math.Clamp(percent, 1, 100), why, generation);
        }
    }

    private async Task WatchAsync(ulong address, int percent, string why, int generation)
    {
        for (int waited = 0; waited < WatchMs; waited += TickMs)
        {
            await Task.Delay(TickMs).ConfigureAwait(false);
            if (Volatile.Read(ref _generation) != generation || _connections.Session?.Address != address)
            {
                return;
            }
            // The level belongs to what the AirPods play: left alone while that is the other device.
            if (!_router.OtherPlays)
            {
                Apply(address, percent, why);
            }
        }
    }

    private void Apply(ulong address, int percent, string why)
    {
        if (_connections.GetDevices().Find(d => d.Address == address)?.Name is not { Length: > 0 } name)
        {
            return;
        }
        foreach (MixerDevice device in _mixer.Devices)
        {
            // Windows names the output "Headphones (<name of the pair>)".
            if (device.Flow == MixerFlow.Output && device.State == MixerState.Active && device.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
            {
                SetVolume(device.Id, percent, why);
            }
        }
    }

    private static unsafe void SetVolume(string id, int percent, string why)
    {
        void* enumerator = null;
        void* device = null;
        void* volume = null;
        try
        {
            if (CoCreateInstance(MmDeviceEnumeratorClass, null, ClsctxAll, MmDeviceEnumeratorInterface, &enumerator) < 0)
            {
                return;
            }
            fixed (char* text = id)
            {
                // IMMDeviceEnumerator::GetDevice
                if (((delegate* unmanaged<void*, char*, void**, int>)Slot(enumerator, 5))(enumerator, text, &device) < 0)
                {
                    return;
                }
            }
            Guid iid = AudioEndpointVolumeInterface;
            // IMMDevice::Activate
            if (((delegate* unmanaged<void*, Guid*, int, void*, void**, int>)Slot(device, 3))(device, &iid, ClsctxAll, null, &volume) < 0)
            {
                return;
            }
            float level;
            int muted;
            // IAudioEndpointVolume::GetMasterVolumeLevelScalar, GetMute
            if (((delegate* unmanaged<void*, float*, int>)Slot(volume, 9))(volume, &level) < 0
                || ((delegate* unmanaged<void*, int*, int>)Slot(volume, 15))(volume, &muted) < 0)
            {
                return;
            }
            float wanted = percent / 100f;
            if (muted == 0 && MathF.Abs(level - wanted) <= Tolerance)
            {
                return;
            }
            // SetMasterVolumeLevelScalar, SetMute
            int set = ((delegate* unmanaged<void*, float, Guid*, int>)Slot(volume, 7))(volume, wanted, null);
            int unmute = muted == 0 ? 0 : ((delegate* unmanaged<void*, int, Guid*, int>)Slot(volume, 14))(volume, 0, null);
            Log.Info("volume", $"AirPods {why}: {level * 100:0} %{(muted == 0 ? "" : " muted")} -> {percent} %, hr=0x{set:X8}/0x{unmute:X8}");
        }
        finally
        {
            Release(volume);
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
