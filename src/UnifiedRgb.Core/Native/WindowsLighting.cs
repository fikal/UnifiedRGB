using Microsoft.Win32;

namespace UnifiedRgb.Core.Native;

/// <summary>Windows Dynamic Lighting (Settings > Personalization) drives any
/// device that has a HID LampArray collection, and it does not share: while it
/// owns a motherboard, the board accepts every vendor report and shows none of
/// them. Nothing in the write path can see that - each packet "lands".
///
/// Seen on an X870E AORUS PRO (048D:5711): every header stayed white under
/// both streaming and built-in effects until the per-device switch below went
/// to 0, and the same packets worked straight after.
///
/// Only the one device's switch is touched. The global switch, and every other
/// Dynamic Lighting device, stay as the user set them.</summary>
public static class WindowsLighting
{
    /// <summary>HID usage page "Lighting and Illumination" (HID Usage Tables,
    /// page 0x59); usage 0x01 on it is LampArray.</summary>
    const ushort LAMP_USAGE_PAGE = 0x59, LAMP_ARRAY_USAGE = 0x01;

    const string Root = @"Software\Microsoft\Lighting";
    const string Enabled = "AmbientLightingEnabled";

    /// <summary>How long Windows gets to let go before the caller writes. Only
    /// spent when the switch was really changed.</summary>
    const int ReleaseSettleMs = 500;

    /// <summary>Take every LampArray interface of this VID/PID away from
    /// Windows. True when a switch was changed. Never throws: a device Windows
    /// keeps is a wrong color, not a reason to lose the device.</summary>
    public static bool Release(string tag, ushort vid, ushort pid)
    {
        try
        {
            bool changed = false;
            foreach (var info in HidNative.Find(vid, pid))
                if (info.UsagePage == LAMP_USAGE_PAGE && info.Usage == LAMP_ARRAY_USAGE
                    && ReleaseIn(Registry.CurrentUser, Root, info.Path))
                {
                    changed = true;
                    Log.Info(tag, "Windows Dynamic Lighting was controlling this device - turned off for this device only");
                }
            if (changed) Thread.Sleep(ReleaseSettleMs);
            return changed;
        }
        catch (Exception ex)
        {
            Log.Warn(tag, $"could not check Windows Dynamic Lighting ({ex.Message}) - if the lights ignore UnifiedRGB, turn it off in Windows Settings");
            return false;
        }
    }

    /// <summary>The registry half, against any root so the harness can run it
    /// on a scratch key. A device with no key yet follows the global switch, so
    /// it is given one unless Dynamic Lighting is off altogether.</summary>
    internal static bool ReleaseIn(RegistryKey hive, string root, string devicePath)
    {
        using (var global = hive.OpenSubKey(root))
        {
            if (global == null) return false;                       // no Dynamic Lighting on this Windows
            if (global.GetValue(Enabled) is int g && g == 0) return false;   // off for everything already
        }
        string sub = $@"{root}\Devices\{DeviceKeyName(devicePath)}";
        using (var existing = hive.OpenSubKey(sub))
            if (existing?.GetValue(Enabled) is int d && d == 0) return false;
        using var key = hive.CreateSubKey(sub);
        key.SetValue(Enabled, 0, RegistryValueKind.DWord);
        return true;
    }

    /// <summary>Windows names the key after the interface path without its
    /// \\?\ prefix. Registry names ignore case, so the lower-case path SetupAPI
    /// returns finds the key Windows made.</summary>
    internal static string DeviceKeyName(string devicePath)
        => devicePath.StartsWith(@"\\?\", StringComparison.Ordinal) ? devicePath[4..] : devicePath;
}
