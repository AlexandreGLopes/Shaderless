using System.Runtime.InteropServices;

namespace Shaderless.App;

/// <summary>
/// Photino::Show saves the SIGCHLD handler, creates the WebKit window and restores what it saved. If .NET installs its
/// own handler in between (it does so with the first process it starts), it gets lost: .NET never learns again that a
/// child exited, every WaitForExitAsync hangs and the scan never ends. Capture installs the handler before the window
/// is created, Restore puts it back right after.
/// </summary>
public static class ChildExitSignal
{
    const int SIGCHLD = 17;
    const int SigactionSize = 256;   // larger than glibc's struct sigaction (152 bytes on 64-bit)

    static PosixSignalRegistration? _registration;   // kept: makes .NET install its handler now, not with the first process
    static byte[]? _handler;

    [DllImport("libc.so.6", SetLastError = true)]
    private static extern int sigaction(int signum, byte[]? act, byte[]? oldact);

    [DllImport("libc.so.6")]
    private static extern int kill(int pid, int sig);

    public static void Capture()
    {
        try
        {
            _registration ??= PosixSignalRegistration.Create(PosixSignal.SIGCHLD, _ => { });
            var current = new byte[SigactionSize];
            if (sigaction(SIGCHLD, null, current) == 0) _handler = current;
        }
        catch (Exception ex) { Console.Error.WriteLine($"Could not save the SIGCHLD handler: {ex.Message}"); }
    }

    public static void Restore()
    {
        if (_handler == null) return;
        try
        {
            if (sigaction(SIGCHLD, _handler, null) != 0) return;
            // children that exited while the handler was missing: .NET checks all of them on any SIGCHLD
            kill(Environment.ProcessId, SIGCHLD);
        }
        catch (Exception ex) { Console.Error.WriteLine($"Could not restore the SIGCHLD handler: {ex.Message}"); }
    }
}
