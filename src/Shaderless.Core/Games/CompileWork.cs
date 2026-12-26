using Shaderless.Core.Drivers;

using System.Globalization;

namespace Shaderless.Core.Games;

/// <summary>State of a game's compile folder, &lt;DataDir&gt;/work/&lt;id&gt;/.</summary>
public static class CompileWork
{
    public static string Root => Path.Combine(AppPaths.DataDir, "work");
    public static string Dir(string gameId) => Path.Combine(Root, gameId);

    /// <summary>Held by a compile, and by whatever writes the game's cache. Null: someone else holds it.</summary>
    public static IDisposable? TryLock(string gameId)
    {
        // outside the work folder: taking it must not create that folder
        string path = Path.Combine(AppPaths.DataDir, "locks", gameId + ".compile");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) when (File.Exists(path)) { return null; }
    }

    /// <summary>Gives the full databases back to a folder a batched compile left split, and removes the batches.
    /// The caller holds the folder's lock. Recordings (games/&lt;id&gt;/recording.db) are never touched.</summary>
    public static void RestoreBatches(string workDir)
    {
        foreach (var name in new[] { "shaderless.db", "shaderless_gen.db" })
        {
            string full = Path.Combine(workDir, name), backup = full + ".full_bak";
            if (File.Exists(backup)) File.Move(backup, full, overwrite: true);
        }
        string batches = Path.Combine(workDir, "_warmer_batches");
        if (Directory.Exists(batches)) Directory.Delete(batches, recursive: true);
    }

    /// <summary>At start: cleans what an interrupted compile left, unless its compiler is still alive. Never throws.</summary>
    public static void CleanLeftovers(string procRoot = "/proc")
    {
        try
        {
            if (!Directory.Exists(Root)) return;
            foreach (var dir in Directory.GetDirectories(Root))
            {
                using var gate = TryLock(Path.GetFileName(dir));
                if (gate != null && !CompilerProcesses.AnyAlive(dir, procRoot)) RestoreBatches(dir);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { CrashLogger.LogException(e, "Compile leftovers"); }
    }

    // ---- measured speed, for the estimate shown before a very large compile ----

    static string RatePath(string gameId) => Path.Combine(RecorderManager.GameDir(gameId), "compile-rate.txt");

    public static void SaveRate(string gameId, double perSecond)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(RatePath(gameId))!);
            File.WriteAllText(RatePath(gameId), perSecond.ToString("0.###", CultureInfo.InvariantCulture));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static double? LoadRate(string gameId)
    {
        try
        {
            return double.TryParse(File.ReadAllText(RatePath(gameId)), CultureInfo.InvariantCulture, out double r) && r > 0 ? r : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public static string Duration(double seconds) => seconds < 90 ? "about a minute"
        : seconds < 90 * 60 ? $"about {Math.Round(seconds / 60)} minutes"
        : $"about {Math.Round(seconds / 3600, 1).ToString(CultureInfo.InvariantCulture)} hours";
}
