using System.Diagnostics;
using System.Runtime.InteropServices;
using Shaderless.App;

namespace Shaderless.Tests;

[TestClass]
[DoNotParallelize]
public class ChildExitSignalTests
{
    [DllImport("libc.so.6")]
    private static extern nint signal(int signum, nint handler);

    [TestMethod]
    public async Task Restore_ReportsChildrenThatExitedWhileTheHandlerWasMissing()
    {
        ChildExitSignal.Capture();
        try
        {
            signal(17, 0);   // SIGCHLD to SIG_DFL, what creating the WebKit window does
            using var missed = Process.Start("true");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(700));
            await Assert.ThrowsAsync<OperationCanceledException>(() => missed.WaitForExitAsync(timeout.Token));

            ChildExitSignal.Restore();
            await missed.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));

            using var later = Process.Start("true");
            await later.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { ChildExitSignal.Restore(); }
    }
}
