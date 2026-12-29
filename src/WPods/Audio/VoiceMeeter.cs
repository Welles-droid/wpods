using System.Runtime.InteropServices;
using Microsoft.Win32;
using WPods.Core;

namespace WPods.Audio;

/// <summary>
/// Output level of the VoiceMeeter bus that plays on the AirPods. VoiceMeeter opens them in exclusive mode, where
/// Windows' own meter always reads 0. Uses VoiceMeeter's Remote API when it is installed and running.
/// </summary>
internal static unsafe partial class VoiceMeeter
{
    private const string UninstallKey = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";
    private const int BusChannels = 8;
    private const int OutputLevel = 3;
    private const long RefreshMs = 5_000;

    private static readonly Lock Gate = new();
    private static string[] s_names = [];
    private static bool s_loaded;
    private static bool s_loggedIn;
    private static nint s_library;
    private static delegate* unmanaged<int> s_dirty;
    private static delegate* unmanaged<int*, int> s_type;
    private static delegate* unmanaged<byte*, char*, int> s_string;
    private static delegate* unmanaged<int, int, float*, int> s_level;
    private static int s_bus = -1;
    private static long s_refreshAt;

    /// <summary>The Windows names of the paired AirPods.</summary>
    public static void SetNames(IEnumerable<string> names)
    {
        lock (Gate)
        {
            s_names = [.. names.Where(static n => n.Length > 0)];
            s_refreshAt = 0;
        }
    }

    /// <summary>A bus plays on the AirPods (as of the last <see cref="Peak"/>).</summary>
    public static bool PlaysOnAirPods
    {
        get
        {
            lock (Gate)
            {
                return s_bus >= 0;
            }
        }
    }

    /// <summary>Peak (1 = full scale) sent to the AirPods; 0 without VoiceMeeter or without such a bus.</summary>
    public static float Peak()
    {
        lock (Gate)
        {
            if (!s_loaded)
            {
                s_loaded = true;
                Load();
            }
            // Negative: VoiceMeeter is not running (it may start later).
            if (!s_loggedIn || s_dirty() < 0)
            {
                s_bus = -1;
                return 0;
            }
            long now = Environment.TickCount64;
            if (now >= s_refreshAt)
            {
                s_refreshAt = now + RefreshMs;
                int bus = FindBus();
                if (bus != s_bus)
                {
                    s_bus = bus;
                    Log.Info("switch", bus < 0 ? "VoiceMeeter: no bus plays on the AirPods" : $"VoiceMeeter: bus {bus} plays on the AirPods");
                }
            }
            float peak = 0;
            for (int c = 0; s_bus >= 0 && c < BusChannels; c++)
            {
                float value = 0;
                if (s_level(OutputLevel, s_bus * BusChannels + c, &value) == 0)
                {
                    peak = Math.Max(peak, value);
                }
            }
            return peak;
        }
    }

    private static int FindBus()
    {
        int type = 0;
        if (s_type(&type) != 0)
        {
            return -1;
        }
        // Hardware buses of VoiceMeeter, Banana and Potato.
        int buses = type switch { 1 => 2, 2 => 3, _ => 5 };
        char* text = stackalloc char[512];
        for (int i = 0; i < buses; i++)
        {
            text[0] = '\0';
            fixed (byte* name = System.Text.Encoding.ASCII.GetBytes($"Bus[{i}].device.name\0"))
            {
                if (s_string(name, text) != 0)
                {
                    continue;
                }
            }
            string device = new(text);
            if (Array.Exists(s_names, n => device.Contains(n, StringComparison.OrdinalIgnoreCase)))
            {
                return i;
            }
        }
        return -1;
    }

    private static void Load()
    {
        try
        {
            using RegistryKey? uninstall = Registry.LocalMachine.OpenSubKey(UninstallKey);
            string? name = uninstall?.GetSubKeyNames().FirstOrDefault(static n => n.StartsWith("VB:Voicemeeter", StringComparison.OrdinalIgnoreCase));
            using RegistryKey? entry = name is null ? null : uninstall!.OpenSubKey(name);
            if (Path.GetDirectoryName((entry?.GetValue("UninstallString") as string)?.Trim('"')) is not { Length: > 0 } folder
                || !NativeLibrary.TryLoad(Path.Combine(folder, "VoicemeeterRemote64.dll"), out s_library))
            {
                return;
            }
            var login = (delegate* unmanaged<int>)NativeLibrary.GetExport(s_library, "VBVMR_Login");
            var logout = (delegate* unmanaged<int>)NativeLibrary.GetExport(s_library, "VBVMR_Logout");
            s_dirty = (delegate* unmanaged<int>)NativeLibrary.GetExport(s_library, "VBVMR_IsParametersDirty");
            s_type = (delegate* unmanaged<int*, int>)NativeLibrary.GetExport(s_library, "VBVMR_GetVoicemeeterType");
            s_string = (delegate* unmanaged<byte*, char*, int>)NativeLibrary.GetExport(s_library, "VBVMR_GetParameterStringW");
            s_level = (delegate* unmanaged<int, int, float*, int>)NativeLibrary.GetExport(s_library, "VBVMR_GetLevel");
            // 1 = connected, but VoiceMeeter is not running yet.
            int result = login();
            s_loggedIn = result is 0 or 1;
            nint end = (nint)logout;
            AppDomain.CurrentDomain.ProcessExit += (_, _) => ((delegate* unmanaged<int>)end)();
            Log.Info("switch", $"VoiceMeeter found, login {result}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or EntryPointNotFoundException or ArgumentException)
        {
            Log.Warn("switch", $"VoiceMeeter not usable: {e.Message}");
        }
    }
}
