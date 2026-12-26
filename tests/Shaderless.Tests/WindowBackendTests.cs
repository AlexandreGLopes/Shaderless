using System.Diagnostics;
using System.Runtime.InteropServices;
using Shaderless.App;

namespace Shaderless.Tests;

[TestClass]
public class WindowBackendTests
{
    [TestMethod]
    [DataRow(null, "wayland-0", "wayland", false, "wayland,x11")]
    [DataRow("", "wayland-0", "wayland", false, "wayland,x11")]
    [DataRow("bogus", "wayland-0", "wayland", false, "wayland,x11")]
    [DataRow("bogus", "wayland-0", "wayland", true, "x11")]
    [DataRow(null, "wayland-0", "wayland", true, "x11")]
    [DataRow(null, null, "wayland", false, "x11")]
    [DataRow(null, "", "wayland", false, "x11")]
    [DataRow(null, "wayland-0", "x11", false, "x11")]
    [DataRow(null, "wayland-0", null, false, "x11")]
    [DataRow("x11", "wayland-0", "wayland", false, "x11")]
    [DataRow("X11", "wayland-0", "wayland", false, "x11")]
    [DataRow("wayland", null, "x11", true, "wayland,x11")]
    [DataRow("Wayland", "wayland-0", "wayland", true, "wayland,x11")]
    public void Choose(string? requested, string? display, string? session, bool nvidia, string expected) =>
        Assert.AreEqual(expected, WindowBackend.Choose(requested, display, session, nvidia).Backend);

    [TestMethod]
    public void HasNvidia_ReadsTheDriverFileAndTheCardVendors_AndAssumesItWhenItCannotTell()
    {
        string dir = Directory.CreateTempSubdirectory("shaderless-drm-").FullName;
        try
        {
            string version = Path.Combine(dir, "version"), drm = Path.Combine(dir, "drm");
            Assert.IsTrue(WindowBackend.HasNvidia(version, drm), "no /sys/class/drm: can't tell");

            void Card(string name, string vendor)
            {
                string device = Path.Combine(drm, name, "device");
                Directory.CreateDirectory(device);
                File.WriteAllText(Path.Combine(device, "vendor"), vendor + "\n");
            }
            Card("card0", "0x1002");
            Directory.CreateDirectory(Path.Combine(drm, "card0-DP-1"));
            Assert.IsFalse(WindowBackend.HasNvidia(version, drm));
            Card("card1", "0x10de");
            Assert.IsTrue(WindowBackend.HasNvidia(version, drm), "hybrid");

            Directory.Delete(Path.Combine(drm, "card1"), true);
            File.WriteAllText(version, "NVRM");
            Assert.IsTrue(WindowBackend.HasNvidia(version, drm));
        }
        finally { Directory.Delete(dir, true); }
    }

    [DllImport("libc.so.6")]
    private static extern IntPtr getenv(string name);

    [TestMethod]
    public void SetNativeOnly_ReachesNativeCode_ButNotProgramsStartedAfter()
    {
        static string ChildSees(string name)
        {
            var start = new ProcessStartInfo("/bin/sh", ["-c", $"printf %s \"${{{name}-unset}}\""]) { RedirectStandardOutput = true };
            using var process = Process.Start(start)!;
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return output;
        }
        string unset = "SHADERLESS_TEST_A_" + Environment.ProcessId, users = "SHADERLESS_TEST_B_" + Environment.ProcessId;
        Environment.SetEnvironmentVariable(users, "theirs");

        WindowBackend.SetNativeOnly(unset, "ours");
        WindowBackend.SetNativeOnly(users, "ours");

        Assert.AreEqual("ours", Marshal.PtrToStringUTF8(getenv(unset)));
        Assert.AreEqual("unset", ChildSees(unset));
        Assert.AreEqual("theirs", ChildSees(users));
        Environment.SetEnvironmentVariable(users, null);
    }
}
