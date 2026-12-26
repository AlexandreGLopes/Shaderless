using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Shaderless.Core.Drivers;

/// <summary>The processes a compile starts (nice, Proton, Wine, the warmer and its wineserver). Wine reparents them away
/// from the process that was launched, so a process tree is not enough: each run marks its environment, and only marked
/// processes, their descendants and ones running the staged executable of the work folder are ever killed.
/// Never by name: the staged executable has the game's name.</summary>
public static class CompilerProcesses
{
    public const string RunVariable = "SHADERLESS_COMPILE_RUN", WorkVariable = "SHADERLESS_COMPILE_WORK";

    /// <param name="Root">The process that was launched, 0 before it starts.</param>
    public sealed class Run(string workDir, string? stagedExe)
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string WorkDir { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workDir));
        public string? StagedExe { get; } = stagedExe;
        public int Root { get; set; }

        public void Mark(ProcessStartInfo start)
        {
            start.EnvironmentVariables[RunVariable] = Id;
            start.EnvironmentVariables[WorkVariable] = WorkDir;
        }
    }

    static readonly object Gate = new();
    static readonly List<Run> Active = [];

    public static Run Begin(string workDir, string? stagedExe)
    {
        var run = new Run(workDir, stagedExe);
        lock (Gate) Active.Add(run);
        return run;
    }

    public static void End(Run run)
    {
        lock (Gate) Active.Remove(run);
    }

    /// <summary>For a signal or the window closing: kills every compile of this process.</summary>
    public static void KillAll()
    {
        List<Run> runs;
        lock (Gate) runs = [.. Active];
        foreach (var run in runs) Kill(run);
    }

    /// <summary>Kills what <paramref name="run"/> started and waits for it to be gone.</summary>
    public static void Kill(Run run, string procRoot = "/proc", Action<int>? kill = null)
    {
        kill ??= pid => { try { _ = SysKill(pid, 9); } catch (DllNotFoundException) { } };
        // again until nothing new shows up: a process may start others while being killed
        for (int attempt = 0; attempt < 50; attempt++)
        {
            var found = Find(run, procRoot);
            if (found.Count == 0) return;
            foreach (var p in found)
                if (StartTime(procRoot, p.Pid) == p.Started) kill(p.Pid);   // not a reused PID
            Thread.Sleep(100);
        }
    }

    /// <summary>True when something is still compiling in <paramref name="workDir"/>. Broader than what is killed:
    /// when in doubt the folder is left alone.</summary>
    public static bool AnyAlive(string workDir, string procRoot = "/proc")
    {
        string dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workDir));
        string unix = dir + "/", windows = "Z:" + unix.Replace('/', '\\');
        foreach (var p in Processes(procRoot))
        {
            if (p.Pid == Environment.ProcessId || p.State == 'Z') continue;
            if (Variable(p.Environment, WorkVariable) == dir) return true;
            if (p.Args.Any(a => a == dir || a.StartsWith(unix, StringComparison.Ordinal) ||
                    a.StartsWith(windows, StringComparison.OrdinalIgnoreCase))) return true;
        }
        return false;
    }

    sealed record Proc(int Pid, int Parent, char State, long Started, string[] Args, string[] Environment);

    static List<Proc> Find(Run run, string procRoot)
    {
        var all = Processes(procRoot).Where(p => p.Pid != System.Environment.ProcessId && p.State != 'Z').ToList();
        string? windows = run.StagedExe == null ? null : "Z:" + run.StagedExe.Replace('/', '\\');
        var ours = all.Where(p => p.Pid == run.Root || Variable(p.Environment, RunVariable) == run.Id ||
            (run.StagedExe != null && p.Args.Any(a => a == run.StagedExe || a.Equals(windows, StringComparison.OrdinalIgnoreCase))))
            .Select(p => p.Pid).ToHashSet();
        for (int before = -1; before != ours.Count;)
        {
            before = ours.Count;
            foreach (var p in all)
                if (ours.Contains(p.Parent)) ours.Add(p.Pid);
        }
        // a wineserver we started may by now serve something else in the same prefix (the game opened from Steam): spare it
        var shared = all.Where(p => !ours.Contains(p.Pid)).Select(p => Variable(p.Environment, "WINEPREFIX"))
            .Where(v => v != null).ToHashSet();
        return all.Where(p => ours.Contains(p.Pid) &&
            !(p.Args is [var first, ..] && first.EndsWith("wineserver", StringComparison.Ordinal) &&
              shared.Contains(Variable(p.Environment, "WINEPREFIX")))).ToList();
    }

    static string? Variable(string[] environment, string name) =>
        environment.FirstOrDefault(e => e.Length > name.Length && e[name.Length] == '=' && e.StartsWith(name, StringComparison.Ordinal))
            ?[(name.Length + 1)..];

    static IEnumerable<Proc> Processes(string procRoot)
    {
        IEnumerable<string> dirs;
        try { dirs = Directory.EnumerateDirectories(procRoot).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var dir in dirs)
        {
            if (!int.TryParse(Path.GetFileName(dir), out int pid)) continue;
            var (parent, state, started) = Stat(dir);
            yield return new Proc(pid, parent, state, started, Strings(Path.Combine(dir, "cmdline")), Strings(Path.Combine(dir, "environ")));
        }
    }

    static string[] Strings(string file)
    {
        try { return File.ReadAllText(file).Split('\0', StringSplitOptions.RemoveEmptyEntries); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    // pid (comm) state ppid ... the 22nd field is the start time
    static (int Parent, char State, long Started) Stat(string dir)
    {
        try
        {
            string stat = File.ReadAllText(Path.Combine(dir, "stat"));
            var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            return (int.Parse(fields[1]), fields[0][0], long.Parse(fields[19]));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            return (0, '?', 0);
        }
    }

    static long StartTime(string procRoot, int pid) => Stat(Path.Combine(procRoot, pid.ToString())).Started;

    [DllImport("libc", EntryPoint = "kill")]
    private static extern int SysKill(int pid, int signal);
}
