using System.Runtime.InteropServices;

namespace Shaderless.Core.Games;

/// <summary>&lt;DataDir&gt;/bin: the Steam launch wrapper (embedded here) and what it needs to find the CLI.</summary>
public static class OfflineWrapper
{
    public static string BinDir => Path.Combine(AppPaths.DataDir, "bin");
    public static string ScriptPath => Path.Combine(BinDir, "steam-launch.sh");
    /// <summary>What the user adds to the game's Steam launch options, before %command%.</summary>
    public static string LaunchOption => $"\"{ScriptPath}\" %command%";

    public static string Script()
    {
        using var stream = typeof(OfflineWrapper).Assembly.GetManifestResourceStream("Shaderless.Core.steam-launch.sh")
            ?? throw new InvalidOperationException("the Steam wrapper is missing from this build");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n").Replace("@APPIDS@", string.Join("|", OfflineEacCatalog.All.Select(g => g.AppId)));
    }

    /// <summary>shaderless-cli beside <paramref name="baseDir"/> (the release's bin/), or in a source build's CLI output.</summary>
    public static string? FindCli(string? baseDir = null)
    {
        string dir = Path.TrimEndingDirectorySeparator(baseDir ?? AppContext.BaseDirectory);
        foreach (var candidate in new[] { dir, (dir + "/").Replace("/Shaderless.App/", "/Shaderless.Cli/").TrimEnd('/') })
            if (File.Exists(Path.Combine(candidate, "shaderless-cli"))) return Path.Combine(candidate, "shaderless-cli");
        return null;
    }

    /// <summary>Writes or updates the wrapper, atomically: a running one keeps the file it started with.</summary>
    public static void Install(string? cliPath)
    {
        Directory.CreateDirectory(BinDir);
        Write(ScriptPath, Script(), executable: true);
        if (cliPath == null) return;   // keeps the last one known
        Write(Path.Combine(BinDir, "cli-path"), cliPath + "\n", executable: false);
        // a dotnet outside the system's folders isn't found from Steam's environment
        string runtime = RuntimeEnvironment.GetRuntimeDirectory();
        int shared = runtime.IndexOf("/shared/Microsoft.NETCore.App/", StringComparison.Ordinal);
        string rootFile = Path.Combine(BinDir, "dotnet-root");
        if (shared > 0) Write(rootFile, runtime[..shared] + "\n", executable: false);
        else File.Delete(rootFile);
    }

    /// <summary>At startup: a failure is logged and the next one tries again.</summary>
    public static void TryInstall(string? cliPath = null)
    {
        try { Install(cliPath ?? FindCli()); }
        catch (Exception e) { CrashLogger.LogException(e, "Offline session wrapper"); }
    }

    static void Write(string path, string content, bool executable)
    {
        if (File.Exists(path) && File.ReadAllText(path) == content && (!executable || (Mode(path) & UnixFileMode.UserExecute) != 0)) return;
        string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, content);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead |
                    (executable ? UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute : UnixFileMode.None));
            File.Move(tmp, path, overwrite: true);
        }
        finally { File.Delete(tmp); }
    }

    static UnixFileMode Mode(string path) => OperatingSystem.IsWindows() ? UnixFileMode.UserExecute : File.GetUnixFileMode(path);
}
