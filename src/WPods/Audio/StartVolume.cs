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
    private const int LogMs = 2_000;
    // The AirPods report their volume some time after connecting: watched this long, and corrected.
    private const int WatchMs = 6_000;
    private const float Tolerance = 0.015f;
    private const int ClsctxAll = 0x17;

    private static readonly Guid MmDeviceEnumeratorClass = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid MmDeviceEnumeratorInterface = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid AudioEndpointVolumeInterface = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    // PKEY_Device_FriendlyName, a VT_LPWSTR.
    private static readonly Guid FriendlyNameFormat = new("A45C254E-DF1C-4EFD-8020-67D146A850E0");
    private const uint FriendlyNameId = 14;
    private const ushort StringType = 31;

    private readonly SettingsStore _settings;
    private readonly ConnectionManager _connections;
    private readonly SmartRouter _router;
    private int _generation;
    private int _watched;
    // Last volume logged in percent, -1 = muted.
    private int _seen = int.MinValue;

    public StartVolume(SettingsStore settings, ConnectionManager connections, SmartRouter router)
    {
        _settings = settings;
        _connections = connections;
        _router = router;
        connections.Attached += session =>
        {
            Begin(session.Address, "connected");
            _ = LogChangesAsync(session.Address, Interlocked.Increment(ref _watched));
        };
        router.Moved += (address, other) =>
        {
            if (other is null)
            {
                Begin(address, "moved here");
            }
        };
    }

    // Only logged: whoever changed it, the AirPods, Windows or the user.
    private async Task LogChangesAsync(ulong address, int watch)
    {
        while (true)
        {
            await Task.Delay(LogMs).ConfigureAwait(false);
            if (Volatile.Read(ref _watched) != watch || _connections.Session?.Address != address)
            {
                return;
            }
            Apply(address, null, "");
        }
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

    private void Apply(ulong address, int? percent, string why)
    {
        if (_connections.GetDevices().Find(d => d.Address == address)?.Name is not { Length: > 0 } name)
        {
            return;
        }
        SetVolume(name, percent, why);
    }

    // Every active output Windows names "Headphones (<name of the pair>)". Not taken from the Mixer: it leaves them out.
    private unsafe void SetVolume(string name, int? percent, string why)
    {
        void* enumerator = null;
        void* outputs = null;
        try
        {
            uint count = 0;
            if (CoCreateInstance(MmDeviceEnumeratorClass, null, ClsctxAll, MmDeviceEnumeratorInterface, &enumerator) < 0
                // IMMDeviceEnumerator::EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE), IMMDeviceCollection::GetCount
                || ((delegate* unmanaged<void*, int, uint, void**, int>)Slot(enumerator, 3))(enumerator, 0, 1, &outputs) < 0
                || ((delegate* unmanaged<void*, uint*, int>)Slot(outputs, 3))(outputs, &count) < 0)
            {
                return;
            }
            for (uint i = 0; i < count; i++)
            {
                void* device = null;
                try
                {
                    // IMMDeviceCollection::Item
                    if (((delegate* unmanaged<void*, uint, void**, int>)Slot(outputs, 4))(outputs, i, &device) >= 0
                        && FriendlyName(device).Contains(name, StringComparison.OrdinalIgnoreCase))
                    {
                        SetVolume(device, percent, why);
                    }
                }
                finally
                {
                    Release(device);
                }
            }
        }
        finally
        {
            Release(outputs);
            Release(enumerator);
        }
    }

    private static unsafe string FriendlyName(void* device)
    {
        void* store = null;
        PropVariant value = default;
        try
        {
            PropertyKey key = new(FriendlyNameFormat, FriendlyNameId);
            // IMMDevice::OpenPropertyStore(STGM_READ), IPropertyStore::GetValue
            return ((delegate* unmanaged<void*, int, void**, int>)Slot(device, 4))(device, 0, &store) >= 0
                && ((delegate* unmanaged<void*, PropertyKey*, PropVariant*, int>)Slot(store, 5))(store, &key, &value) >= 0
                && value.Type == StringType ? new string((char*)value.Value) : "";
        }
        finally
        {
            _ = PropVariantClear(&value);
            Release(store);
        }
    }

    private unsafe void SetVolume(void* device, int? percent, string why)
    {
        void* volume = null;
        try
        {
            Guid iid = AudioEndpointVolumeInterface;
            float level;
            int muted;
            // IMMDevice::Activate, IAudioEndpointVolume::GetMasterVolumeLevelScalar, GetMute
            if (((delegate* unmanaged<void*, Guid*, int, void*, void**, int>)Slot(device, 3))(device, &iid, ClsctxAll, null, &volume) < 0
                || ((delegate* unmanaged<void*, float*, int>)Slot(volume, 9))(volume, &level) < 0
                || ((delegate* unmanaged<void*, int*, int>)Slot(volume, 15))(volume, &muted) < 0)
            {
                return;
            }
            int now = muted == 0 ? (int)MathF.Round(level * 100) : -1;
            if (now != _seen)
            {
                Log.Info("volume", $"Windows volume of the AirPods: {level * 100:0} %{(muted == 0 ? "" : " muted")}");
                _seen = now;
            }
            if (percent is null)
            {
                return;
            }
            float wanted = percent.Value / 100f;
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
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PropertyKey(Guid format, uint id)
    {
        public readonly Guid Format = format;
        public readonly uint Id = id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Type;
        private readonly ushort _reserved1;
        private readonly ushort _reserved2;
        private readonly ushort _reserved3;
        public nint Value;
        private readonly nint _rest;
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

    [LibraryImport("ole32.dll")]
    private static unsafe partial int PropVariantClear(PropVariant* value);
}
