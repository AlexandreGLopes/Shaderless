using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Shaderless.Core.Models;
using Shaderless.Engine.App;
using Shaderless.Engine.Planning;
using Names = Shaderless.Core.Games.OfflineSessionNames;
using Store = Shaderless.Core.Games.OfflineSessionStore;

namespace Shaderless.Core.Games;

public enum OfflinePrepareStatus { Prepared, Expired, Failed }

/// <param name="Launcher">full path of the anti-cheat launcher the wrapper replaces with <paramref name="Exe"/></param>
public sealed record OfflinePrepareResult(
    OfflinePrepareStatus Status, IReadOnlyList<string> Messages, string? Nonce = null, string? Launcher = null, string? Exe = null);

public sealed record OfflinePrepareOptions
{
    public string ProcRoot { get; init; } = "/proc";
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    public TimeSpan LockWait { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>Tests: where the recorder's DLLs come from.</summary>
    internal string? NativeDir { get; init; }
    /// <summary>The arguments of Steam's command that end in .exe (the wrapper's --command-exe): where an untested game's
    /// anti-cheat launcher comes from (5.10).</summary>
    public IReadOnlyList<string> CommandExes { get; init; } = [];
    /// <summary>Tests: the settings to read the untested-games option from; null reads the data folder's.</summary>
    internal AppSettings? Settings { get; init; }
    /// <summary>Tests: called after each step, to fail or interrupt there.</summary>
    internal Action<string>? Checkpoint { get; init; }
    /// <summary>Tests: false leaves everything as an interrupted process would.</summary>
    internal bool CleanUpOnFailure { get; init; } = true;
}

/// <summary>Section 5.5: validates, backs up the save, writes the journal and only then installs the recorder. Run by the
/// Steam wrapper, which holds wrapper.lock; nothing else installs next to a game with anti-cheat.</summary>
public static class OfflinePrepare
{
    const int BackupsKept = 5;

    sealed class Refused(string reason) : Exception(reason);

    public static OfflinePrepareResult Run(string appId, OfflinePrepareOptions? options = null)
    {
        var o = options ?? new OfflinePrepareOptions();
        var messages = new List<string>();
        OfflinePrepareResult Fail(string message)
        {
            messages.Add(message);
            return new(OfflinePrepareStatus.Failed, messages);
        }

        if (!Store.IsValidAppId(appId)) return Fail($"'{appId}' is not a Steam AppId");
        if (!Store.IsWrapperRunning(appId)) return Fail("offline-prepare is run by the Steam wrapper only (wrapper.lock isn't held)");

        bool journalled = false;
        try
        {
            using (var gate = Store.TryLock(appId, o.LockWait, o.Clock))
            {
                if (gate == null) return Fail("another Shaderless process is working on this session");
                if (Store.HasJournal(appId)) return Fail("a previous session is still pending");
                try
                {
                    return Prepare(appId, o, messages, ref journalled);
                }
                catch (Exception e) when (e is Refused or IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    messages.Add(e.Message);
                }
                finally
                {
                    // consumed: the journal (if any) is what blocks the game from here on
                    if (o.CleanUpOnFailure) Store.DeleteRequest(appId);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            messages.Add(e.Message);
        }

        // the session lock is free again: take out whatever was installed
        if (journalled && o.CleanUpOnFailure)
        {
            var cleanup = OfflineCleanup.Clean(appId, new OfflineCleanupOptions { FromWrapper = true, ProcRoot = o.ProcRoot, Clock = o.Clock });
            messages.AddRange(cleanup.Messages);
        }
        return new(OfflinePrepareStatus.Failed, messages);
    }

    static OfflinePrepareResult Prepare(string appId, OfflinePrepareOptions o, List<string> messages, ref bool journalled)
    {
        void Step(string name) => o.Checkpoint?.Invoke(name);

        // consume the request
        string requestPath = File.Exists(Store.TakenRequestPath(appId)) ? Store.TakenRequestPath(appId) : Store.RequestPath(appId);
        if (!File.Exists(requestPath)) throw new Refused("there is no offline request");
        var request = Store.ReadRequestFile(appId, requestPath) ?? throw new Refused("the offline request can't be read");
        if (request.IsExpired(o.Clock))
        {
            Store.DeleteRequest(appId);
            messages.Add("the offline request expired: the game opens normally");
            return new(OfflinePrepareStatus.Expired, messages);
        }
        // kept as "taken" until the journal exists, so the game stays blocked in the app meanwhile
        if (requestPath != Store.TakenRequestPath(appId)) File.Move(requestPath, Store.TakenRequestPath(appId), overwrite: true);
        Step("consumed");

        var (info, install, exe, launcher, game) = Validate(appId, request, o);
        string exeDir = Path.GetDirectoryName(exe)!;
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        string store = RecorderManager.RecordingPath(appId);
        var files = RecorderManager.RecorderFiles(info, $"[shaderless]\r\narmed=offline-eac\r\nsession={nonce}\r\n", o.NativeDir).ToList();
        Step("validated");

        // keys are made in the data folder, then copied into the game's like every other file; there are none without a recording
        foreach (var stale in Directory.EnumerateFiles(Store.StateDir(appId), "keys.*")) File.Delete(stale);
        string keysSource = Path.Combine(Store.StateDir(appId), $"keys.{nonce}.tmp");
        if (File.Exists(store))
            using (Recordings.Lock(store, TimeSpan.FromSeconds(10))) Recordings.WriteKeys(store, null, keysSource);
        // the recorder is armed last
        if (File.Exists(keysSource)) files.Insert(files.Count - 1, new(Recordings.KeysFile, keysSource, null));

        game = game with { SaveFolders = BackUpSaves(appId, game, info, o, messages) };
        Step("saves");

        var original = OfflineSnapshot.Take(install);
        Step("snapshot");

        var names = files.Select(f => f.Name).ToList();
        var hashes = files.Where(f => Names.IsProxyDll(f.Name)).ToDictionary(f => f.Name, f => Names.HashFile(f.Source!));
        var journal = new OfflineJournal
        {
            State = OfflineSessionState.Preparing, Nonce = nonce, InstallPath = install, ExeDir = exeDir,
            BuildId = OfflineSnapshot.ReadBuildId(install, appId), Original = original, Hashes = hashes, Entry = game,
            Created = [.. names, .. names.Select(n => Names.Temp(n, nonce)), .. Names.RecorderOutputs],
        };
        Store.WriteJournal(appId, journal);
        journalled = true;
        File.Delete(Store.TakenRequestPath(appId));
        Step("journal");

        foreach (var file in files)
        {
            string temp = Path.Combine(exeDir, Names.Temp(file.Name, nonce)), target = Path.Combine(exeDir, file.Name);
            using (var to = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                if (file.Source != null)
                    using (var from = File.OpenRead(file.Source)) from.CopyTo(to);
                else to.Write(System.Text.Encoding.UTF8.GetBytes(file.Text!));
                to.Flush(flushToDisk: true);
            }
            Step($"temp:{file.Name}");
            File.Move(temp, target, overwrite: false);
            Step($"file:{file.Name}");
        }
        File.Delete(keysSource);
        Store.SyncDirectory(exeDir);
        Store.WriteJournal(appId, journal with { State = OfflineSessionState.Running });
        Step("running");
        return new(OfflinePrepareStatus.Prepared, messages, nonce, launcher, exe);
    }

    static (GameInfo Info, string Install, string Exe, string Launcher, OfflineEacGame Game) Validate(
        string appId, OfflineRequest request, OfflinePrepareOptions o)
    {
        if (request.GameId != appId) throw new Refused("only a native Steam install is supported");
        string install = Path.TrimEndingDirectorySeparator(request.InstallPath);
        if (!Path.IsPathRooted(install) || Path.GetFullPath(install) != install || install.Any(char.IsControl))
            throw new Refused("invalid game folder path");
        if (!IsNativeSteamInstall(appId, install))
            throw new Refused($"{install} isn't a native Steam install of AppId {appId}");

        var probe = new GameInfo(appId, Path.GetFileName(install), GameSource.Steam, install, install, request.PrefixPath, null,
            GameEngine.Unknown, CacheState.NeedsCompilation, 0, 0, null);
        var game = OfflineEacResolver.Resolve(probe, o.Settings) ?? throw new Refused(
            $"AppId {appId} is not in the offline catalog, and no EasyAntiCheat settings.json of this install names its exe " +
            "(or 'Allow Offline Record on untested EasyAntiCheat games' is off)");
        if (!game.Tested && Store.ReadEntry(appId) is { } requested && !requested.Exe.Equals(game.Exe, StringComparison.Ordinal))
            throw new Refused("the game's anti-cheat settings changed since the request was made");

        string exe = Path.Combine(install, game.Exe);
        string launcher = game.Tested ? Path.Combine(install, game.Launcher!) : FindLauncher(install, exe, o.CommandExes);
        if (!File.Exists(exe)) throw new Refused($"the game's exe wasn't found: {exe}");
        if (!File.Exists(launcher)) throw new Refused($"the anti-cheat launcher wasn't found: {launcher}");
        string current = install;
        foreach (var part in game.ExeRelativeDir.Split('/', StringSplitOptions.RemoveEmptyEntries))
            if (new DirectoryInfo(current = Path.Combine(current, part)).LinkTarget != null)
                throw new Refused($"{current} is a symbolic link, which is never followed");
        string exeDir = Path.GetDirectoryName(exe)!;

        var info = new GameInfo(appId, Path.GetFileName(install), GameSource.Steam, install, exe, request.PrefixPath, null,
            GameEngine.Unknown, CacheState.NeedsCompilation, 0, 0, null);
        if (RecorderManager.ExeDir(info) != exeDir) throw new Refused($"the game's exe isn't the one in {exeDir}");

        var found = RecorderManager.DetectAntiCheat(info, exeDir, Shaderless.Engine.AntiCheat.None);
        if (found != Shaderless.Engine.AntiCheat.EasyAntiCheat)
            throw new Refused($"expected EasyAntiCheat in the game's folder, found {found}");
        var other = RecorderManager.DetectAntiCheat(info, exeDir, Shaderless.Engine.AntiCheat.EasyAntiCheat);
        if (other != Shaderless.Engine.AntiCheat.None) throw new Refused($"another anti-cheat was found: {other}");

        if (OfflineCleanup.ActiveReason(game, exeDir, o.ProcRoot) is { } active) throw new Refused(active);
        if (Store.IsCompiling(appId)) throw new Refused("the game is being compiled");

        // every name the session would create must be free, and no other layer may be there
        var mine = new[] { "d3d12.dll", "dxgi.dll", "shaderless.ini", "shaderless.armed", Recordings.KeysFile }.Concat(Names.RecorderOutputs);
        foreach (var entry in Directory.EnumerateFileSystemEntries(exeDir).Select(Path.GetFileName))
            if (mine.Contains(entry, StringComparer.OrdinalIgnoreCase) || entry!.StartsWith("reshade", StringComparison.OrdinalIgnoreCase))
                throw new Refused($"{Path.Combine(exeDir, entry!)} already exists: not touching the folder");
        if (Shaderless.Engine.Games.ReShade.Detect(RecorderManager.EngineGame(info, exeDir)) is not null)
            throw new Refused("ReShade is installed in the game's folder");

        if (RecorderManager.OfflineRecorderProblem(o.NativeDir) is { } problem) throw new Refused(problem);
        return (info, install, exe, launcher, game);
    }

    /// <summary>5.10, item 4: Steam's command runs the game through one launcher in the install folder, which is not the exe.</summary>
    /// Paths are compared with links resolved: Steam's command and the scan can reach the same library by different paths
    /// (Debian and Ubuntu: ~/.steam/steam is a link to ~/.steam/debian-installation). The launcher is returned as Steam's
    /// command spells it, so the wrapper finds that exact argument.
    static string FindLauncher(string install, string exe, IReadOnlyList<string> commandExes)
    {
        static string Canonical(string p) => Shaderless.Core.AppPaths.GetCanonicalPath(p);
        string root = Canonical(install), game = Canonical(exe);
        var inside = commandExes
            .Where(p => Path.IsPathRooted(p) && Canonical(p).StartsWith(root + "/", StringComparison.Ordinal))
            .GroupBy(Canonical, StringComparer.Ordinal).Select(g => (Canonical: g.Key, AsGiven: Path.GetFullPath(g.First()))).ToList();
        if (inside.Any(p => p.Canonical == game)) throw new Refused("Steam's command already runs the game's exe, not a launcher");
        if (inside.Count != 1) throw new Refused("the game doesn't start through a single launcher in its folder");
        return inside[0].AsGiven;
    }

    /// <summary>&lt;library&gt;/steamapps/common/&lt;folder&gt;, with that folder in the library's appmanifest.</summary>
    internal static bool IsNativeSteamInstall(string appId, string install)
    {
        var common = Directory.GetParent(install);
        var steamapps = common?.Parent;
        if (common?.Name != "common" || steamapps?.Name != "steamapps") return false;
        if (Shaderless.Core.AppPaths.GetCanonicalPath(install).Contains("/.var/app/", StringComparison.Ordinal)) return false;
        string manifest = Path.Combine(steamapps.FullName, $"appmanifest_{appId}.acf");
        if (!File.Exists(manifest)) return false;
        string dir = Regex.Match(File.ReadAllText(manifest), @"""installdir""\s+""([^""]+)""").Groups[1].Value;
        return dir.Equals(Path.GetFileName(install), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns the folders backed up (relative to the prefix's user folder).</summary>
    static IReadOnlyList<string> BackUpSaves(string appId, OfflineEacGame game, GameInfo info, OfflinePrepareOptions o, List<string> messages)
    {
        string user = OfflineSaves.UserDir(appId, info.InstallPath, info.PrefixPath);
        Action<string> copy;
        IReadOnlyList<string> folders;
        if (game.Tested)
        {
            string saves = Path.Combine(user, game.Saves!);
            if (!Directory.Exists(saves))
            {
                messages.Add($"no save folder at {saves}: nothing to back up");
                return [game.Saves!];
            }
            copy = to => CopyFolder(new DirectoryInfo(saves), to);
            folders = [game.Saves!];
        }
        else
        {
            var plan = OfflineSaves.Measure(user);
            if (plan.Folders.Count == 0)
            {
                messages.Add($"no AppData, Documents or Saved Games in {user}: nothing to back up");
                return [];
            }
            if (plan.Bytes > OfflineSaves.Limit)
                throw new Refused($"the save folders are too big to back up ({OfflineSaves.Describe(plan)}; the limit is {OfflineSaves.FormatBytes(OfflineSaves.Limit)}). The game was not opened");
            copy = to => OfflineSaves.Copy(user, plan, to);
            folders = plan.Folders;
        }

        string root = Path.Combine(RecorderManager.GameDir(appId), "save-backups");
        Directory.CreateDirectory(root);
        string stamp = o.Clock.GetUtcNow().ToLocalTime().ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        string target = Path.Combine(root, stamp);
        for (int n = 2; Directory.Exists(target); n++) target = Path.Combine(root, $"{stamp}-{n}");
        string partial = target + ".partial";
        try
        {
            copy(partial);
            Directory.Move(partial, target);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { if (Directory.Exists(partial)) Directory.Delete(partial, true); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
            throw new Refused($"the save couldn't be backed up: {e.Message}");
        }
        messages.Add($"save backed up to {target}");

        int kept = game.Tested ? BackupsKept : OfflineSaves.BackupsKept;
        var old = Directory.EnumerateDirectories(root)
            .Where(d => Regex.IsMatch(Path.GetFileName(d), @"^\d{8}-\d{6}(-\d+)?$"))
            .OrderByDescending(Directory.GetCreationTimeUtc).ThenByDescending(d => d, StringComparer.Ordinal)
            .Where(d => d != target).Skip(kept - 1).ToList();
        foreach (var dir in old)
            try { Directory.Delete(dir, true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { messages.Add($"couldn't remove the old backup {dir}: {e.Message}"); }
        return folders;
    }

    static void CopyFolder(DirectoryInfo from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var entry in from.EnumerateFileSystemInfos())
        {
            string target = Path.Combine(to, entry.Name);
            if (entry.LinkTarget is { } link) File.CreateSymbolicLink(target, link);
            else if (entry is DirectoryInfo dir) CopyFolder(dir, target);
            else
            {
                using var source = File.OpenRead(entry.FullName);
                using var copy = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
                source.CopyTo(copy);
                copy.Flush(flushToDisk: true);
            }
        }
    }
}
