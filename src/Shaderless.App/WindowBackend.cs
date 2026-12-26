using System.Runtime.InteropServices;

namespace Shaderless.App;

/// <summary>
/// Which GDK backend the window uses. Under XWayland, WebKitGTK stops drawing after the window is minimized
/// during a compile; native Wayland doesn't, but is only chosen where it is known to work.
/// </summary>
public static class WindowBackend
{
    const string X11 = "x11";
    const string Wayland = "wayland,x11";   // GTK falls back to X11 by itself

    public static (string Backend, string Reason) Choose(string? requested, string? waylandDisplay, string? sessionType, bool nvidia)
    {
        if (string.Equals(requested, "x11", StringComparison.OrdinalIgnoreCase)) return (X11, "SHADERLESS_WINDOW_BACKEND=x11");
        if (string.Equals(requested, "wayland", StringComparison.OrdinalIgnoreCase)) return (Wayland, "SHADERLESS_WINDOW_BACKEND=wayland");
        if (string.IsNullOrEmpty(waylandDisplay) || sessionType != "wayland") return (X11, "not a Wayland session");
        return nvidia ? (X11, "NVIDIA GPU") : (Wayland, "Wayland session without NVIDIA");
    }

    /// <summary>True on any NVIDIA GPU, hybrid laptops included, and when that can't be told.</summary>
    public static bool HasNvidia(string driverVersionFile = "/proc/driver/nvidia/version", string drmDir = "/sys/class/drm")
    {
        try
        {
            if (File.Exists(driverVersionFile)) return true;
            foreach (var card in Directory.EnumerateDirectories(drmDir, "card*"))
            {
                string vendor = Path.Combine(card, "device", "vendor");   // connectors (card0-DP-1) have none
                if (File.Exists(vendor) && File.ReadAllText(vendor).Trim().Equals("0x10de", StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        catch (Exception) { return true; }
    }

    [DllImport("libc.so.6", SetLastError = true)]
    private static extern int setenv(string name, string value, int overwrite);

    /// <summary>Seen by the native libraries loaded here (GTK, WebKit), not by programs started from .NET.</summary>
    public static void SetNativeOnly(string name, string value)
    {
        // .NET copies the native environment when first asked for it: take the copy before changing the native one
        _ = Environment.GetEnvironmentVariables();
        try { setenv(name, value, 1); } catch { }
    }
}
