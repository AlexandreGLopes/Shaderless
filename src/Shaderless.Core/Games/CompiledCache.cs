using Shaderless.Core.Drivers;
using Shaderless.Core.Models;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace Shaderless.Core.Games;

/// <summary>Counts over the driver folders that have something compiled.</summary>
public sealed record CacheComparison(long New, long Common, long OnlyGame, string? Problem = null);

public enum CacheApplyStatus
{
    Done,
    /// <summary>The game already has everything: nothing was written.</summary>
    Nothing,
    /// <summary>Call again with the confirmation: nothing was written.</summary>
    NeedsConfirmation,
    Refused,
    Failed,
}

public sealed record CacheApplyResult(CacheApplyStatus Status, string Message)
{
    public bool Ok => Status is CacheApplyStatus.Done or CacheApplyStatus.Nothing;
}

public sealed record CacheApplyOptions
{
    /// <summary>The user confirmed what the message of <see cref="CacheApplyStatus.NeedsConfirmation"/> said.</summary>
    public bool Yes { get; init; }
    /// <summary>Another folder with a <c>mesa_shader_cache_sf</c> to take from (a compile made by an older version).</summary>
    public string? From { get; init; }
    public string ProcRoot { get; init; } = "/proc";
    public long LargeAddThreshold { get; init; } = 200_000;
    public Func<string, long> FreeSpace { get; init; } = path => new DriveInfo(path).AvailableFreeSpace;
    /// <summary>Tests: called after each step, to interrupt there.</summary>
    internal Action<string>? Checkpoint { get; init; }
}

/// <summary>A native Steam game on Mesa is compiled into <c>&lt;DataDir&gt;/compiled/&lt;appid&gt;/</c>; only an explicit
/// Add or Replace writes to the cache the game reads, with a backup first (docs/offline-eac-session.md, 6.2).</summary>
public static class CompiledCache
{
    const string FozFolder = "mesa_shader_cache_sf", TmpSuffix = ".shaderless-tmp", ManifestName = "manifest.json";
    const int BackupsKept = 2;

    public static bool Applies(GameInfo game, bool mesa) =>
        mesa && game.Source == GameSource.Steam && !game.IsFlatpak &&
        !ProtonRunner.IsFlatpakGame(game.Id, game.InstallPath, game.PrefixPath) && OfflineSessionStore.IsValidAppId(game.RawId);

    public static string Root => Path.Combine(AppPaths.DataDir, "compiled");
    public static string PathFor(string appId) => Path.Combine(Root, RequireAppId(appId));
    public static string BackupRoot(string key) => Path.Combine(AppPaths.DataDir, "cache-backups", RequireKey(key));

    /// <summary>Folder name under cache-backups: the AppId of a native Steam game, otherwise a name built from the game's id.</summary>
    public static string BackupKey(GameInfo game)
    {
        if (game.Source == GameSource.Steam && !game.IsFlatpak && OfflineSessionStore.IsValidAppId(game.RawId)) return game.RawId;
        var chars = game.Id.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_').ToArray();
        return $"{game.Source.ToString().ToLowerInvariant()}-{new string(chars).Trim('.')}";
    }

    static string RequireKey(string key) =>
        !string.IsNullOrEmpty(key) && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') && key.Trim('.').Length > 0
            ? key : throw new ArgumentException($"'{key}' can't be a backup folder name");
    public static string GameCachePath(GameInfo game) => ProtonRunner.GetSteamShaderCachePath(game.Id, game.InstallPath, game.PrefixPath);

    static string RequireAppId(string appId) =>
        OfflineSessionStore.IsValidAppId(appId) ? appId : throw new ArgumentException($"'{appId}' is not a Steam AppId");

    public static (long Bytes, int Files) Stats(string appId)
    {
        string dir = PathFor(appId);
        if (!Directory.Exists(dir)) return (0, 0);
        var sum = ProtonRunner.SumUniqueFileBytes(Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .Where(ProtonRunner.IsCompiledShaderCacheFile).ToArray());
        return (sum.Bytes, sum.UniqueFiles);
    }

    /// <summary>Deletes what was compiled. The game's cache and the backups stay.</summary>
    public static bool Clear(string gameId, string appId)
    {
        using var gate = CompileWork.TryLock(gameId);
        if (gate == null) return false;
        if (Directory.Exists(PathFor(appId))) Directory.Delete(PathFor(appId), recursive: true);
        RecorderManager.ClearWarmedKeys(gameId);
        return true;
    }

    public static void ClearAll()
    {
        if (!Directory.Exists(Root)) return;
        foreach (var dir in Directory.GetDirectories(Root))
        {
            string appId = Path.GetFileName(dir);
            if (!OfflineSessionStore.IsValidAppId(appId)) continue;
            try { Clear(appId, appId); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { CrashLogger.LogException(e, "Clear compiled cache"); }
        }
    }

    // ---- comparison ----

    /// <summary>Driver folders (&lt;key&gt;/&lt;gpu&gt;, relative to mesa_shader_cache_sf) with a database under <paramref name="root"/>.</summary>
    static List<string> DriverFolders(string root)
    {
        string sf = Path.Combine(root, FozFolder);
        var list = new List<string>();
        if (!Directory.Exists(sf)) return list;
        foreach (var key in Directory.GetDirectories(sf))
            foreach (var gpu in Directory.GetDirectories(key))
                if (FozDb.Exists(gpu))
                    list.Add(Path.GetRelativePath(sf, gpu));
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    sealed record FolderDiff(string Relative, string SourceDir, string TargetDir, List<FozRecord> Source, List<FozRecord> New, long Common, long OnlyGame);

    static List<FolderDiff> Diff(string source, string gameCache)
    {
        var result = new List<FolderDiff>();
        foreach (var relative in DriverFolders(source))
        {
            string from = Path.Combine(source, FozFolder, relative), to = Path.Combine(gameCache, FozFolder, relative);
            if (!File.Exists(Path.Combine(from, FozDb.DataName)) || !File.Exists(Path.Combine(from, FozDb.IndexName))) continue;
            var compiled = FozDb.Read(from, tolerateTornTail: true);
            if (compiled.Count == 0) continue;   // an empty database never replaces anything
            var game = FozDb.Exists(to) ? FozDb.Read(to) : [];
            var have = game.Select(r => r.Key).ToHashSet();
            var seen = new HashSet<FozKey>();
            var add = new List<FozRecord>();
            long common = 0;
            foreach (var r in compiled)
            {
                if (!seen.Add(r.Key)) continue;
                if (have.Contains(r.Key)) common++;
                else add.Add(r);
            }
            result.Add(new(relative, from, to, compiled, add, common, have.Count - common));
        }
        return result;
    }

    public static CacheComparison Compare(string source, string gameCache)
    {
        try
        {
            var diff = Diff(source, gameCache);
            return new(diff.Sum(d => (long)d.New.Count), diff.Sum(d => d.Common), diff.Sum(d => d.OnlyGame));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(0, 0, 0, e.Message); }
    }

    static readonly ConcurrentDictionary<string, (string Stamp, CacheComparison Result)> _comparisons = new();

    /// <summary>For a scan. Re-reads only changed files.</summary>
    public static CacheApplyInfo Summarize(GameInfo game)
    {
        string source = PathFor(game.RawId), target = GameCachePath(game);
        var folders = DriverFolders(source);
        bool hasBackup = LatestApplied(game.RawId) != null;
        if (folders.Count == 0) return new CacheApplyInfo(Stats(game.RawId).Bytes, 0, 0, 0, hasBackup);

        var stamp = string.Join(';', folders.SelectMany(f => new[] { source, target }
            .SelectMany(root => new[] { FozDb.DataName, FozDb.IndexName }.Select(n => new FileInfo(Path.Combine(root, FozFolder, f, n)))))
            .Select(i => i.Exists ? $"{i.FullName}:{i.Length}:{i.LastWriteTimeUtc.Ticks}" : i.FullName));
        if (!_comparisons.TryGetValue(source, out var cached) || cached.Stamp != stamp)
        {
            cached = (stamp, Compare(source, target));
            if (cached.Result.Problem == null) _comparisons[source] = cached;
        }
        var c = cached.Result;
        return new CacheApplyInfo(Stats(game.RawId).Bytes, c.New, c.Common, c.OnlyGame, hasBackup, c.Problem);
    }

    // ---- safety ----

    /// <summary>Why the game's cache can't be written now, or null.</summary>
    static string? BlockReason(GameInfo game, CacheApplyOptions o)
    {
        if (OfflineSessionGuard.LaunchBlockReason(game) is { } session) return session;
        if (OfflineSessionStore.IsWrapperRunning(game.RawId)) return "the Steam launch of this game is still running";
        if (ProtonRunner.IsGameRunning(game, o.ProcRoot)) return $"'{game.Name}' is running. Close the game first";
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(o.ProcRoot))
            {
                if (!Path.GetFileName(dir).All(char.IsAsciiDigit)) continue;
                string argv0;
                try { argv0 = File.ReadAllText(Path.Combine(dir, "cmdline")).Split('\0')[0]; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                if (argv0[(argv0.LastIndexOf('/') + 1)..].StartsWith("fossilize_replay", StringComparison.Ordinal))
                    return "Steam is processing shaders (fossilize_replay). Wait for it to finish";
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"{o.ProcRoot} can't be listed ({e.Message})"; }
        return null;
    }

    static string? FilesInUse(IEnumerable<string> files, CacheApplyOptions o)
    {
        foreach (var file in files)
        {
            var info = new FileInfo(file);
            if (info.LinkTarget != null) return $"{file} is a symbolic link";
            if (info.Exists && RecorderManager.IsFileOpenByExternalProcess(file, o.ProcRoot)) return $"{file} is open in another process";
        }
        return null;
    }

    /// <summary>Held while the game's cache is written: no compile, offline session or other apply meanwhile.</summary>
    sealed class Gate(IDisposable compile, IDisposable? session) : IDisposable
    {
        public void Dispose() { session?.Dispose(); compile.Dispose(); }
    }

    static Gate? TryGate(GameInfo game)
    {
        var compile = CompileWork.TryLock(game.Id);
        if (compile == null) return null;
        if (OfflineEacCatalog.Find(game.RawId) == null) return new(compile, null);
        var session = OfflineSessionStore.TryCompileLock(game.RawId);
        if (session != null) return new(compile, session);
        compile.Dispose();
        return null;
    }

    // ---- transactions ----

    /// <param name="Path">Relative to the game's cache folder, or to <paramref name="Root"/> when that is set (a file elsewhere,
    /// such as the vkd3d-proton.cache in the game's folder).</param>
    sealed record BackupFile(string Path, bool Existed, string? Before, string? After, string? Root = null);

    sealed record Manifest(int Version, string Kind, string State, string GameCache, List<BackupFile> Files);

    const string Preparing = "preparing", Applying = "applying", Applied = "applied", Undoing = "undoing";
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    static Manifest? ReadManifest(string dir)
    {
        try
        {
            var m = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(Path.Combine(dir, ManifestName)), Json);
            return m is { Version: 1, GameCache: not null, Files: not null } &&
                m.Files.All(f => f.Path != null && !System.IO.Path.IsPathRooted(f.Path) && !f.Path.Split('/').Contains("..") &&
                                 (f.Root == null || System.IO.Path.IsPathRooted(f.Root))) ? m : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    static void WriteManifest(string dir, Manifest manifest)
    {
        string path = Path.Combine(dir, ManifestName), tmp = path + TmpSuffix;
        using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write))
        {
            JsonSerializer.Serialize(f, manifest, Json);
            f.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
        OfflineSessionStore.SyncDirectory(dir);
    }

    /// <summary>Where the file lives (or lived) in the game's folders.</summary>
    static string Abs(Manifest m, BackupFile f) => Path.Combine(f.Root ?? m.GameCache, f.Path);

    /// <summary>Where the file is kept, relative to the backup folder.</summary>
    static string Stored(BackupFile f) => f.Root == null
        ? Path.Combine("files", f.Path)
        : Path.Combine("files", "_elsewhere", Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(f.Root)))[..16], f.Path);

    static IEnumerable<string> Backups(string appId) => Directory.Exists(BackupRoot(appId))
        ? Directory.GetDirectories(BackupRoot(appId)).OrderDescending(StringComparer.Ordinal)
        : [];

    static (string Dir, Manifest Manifest)? LatestApplied(string appId)
    {
        foreach (var dir in Backups(appId))
            if (ReadManifest(dir) is { State: Applied } m) return (dir, m);
        return null;
    }

    static string? Hash(string path)
    {
        if (!File.Exists(path)) return null;
        using var f = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(f));
    }

    static void CopyDurably(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        using var source = File.OpenRead(from);
        using var target = new FileStream(to, FileMode.Create, FileAccess.Write);
        source.CopyTo(target);
        target.Flush(flushToDisk: true);
    }

    static string Temp(string path) => $"{path}.{Guid.NewGuid():N}{TmpSuffix}";

    static void RemoveTemps(Manifest m)
    {
        foreach (var dir in m.Files.Select(f => Path.GetDirectoryName(Abs(m, f))!).Distinct())
            if (Directory.Exists(dir))
                foreach (var tmp in Directory.GetFiles(dir, "foz_cache*" + TmpSuffix))
                    File.Delete(tmp);
    }

    /// <summary>Puts the backup's files back, data before index. Safe to repeat.</summary>
    static void Restore(string backup, Manifest m, IEnumerable<BackupFile> files, Action<string>? checkpoint = null)
    {
        foreach (var file in files.OrderBy(f => Path.GetDirectoryName(f.Path), StringComparer.Ordinal)
                     .ThenBy(f => Path.GetFileName(f.Path) == FozDb.DataName ? 0 : 1))
        {
            string target = Abs(m, file);
            if (!file.Existed) File.Delete(target);
            else if (Hash(target) != file.Before)
            {
                string tmp = Temp(target);
                CopyDurably(Path.Combine(backup, Stored(file)), tmp);
                File.Move(tmp, target, overwrite: true);
            }
            if (Directory.Exists(Path.GetDirectoryName(target))) OfflineSessionStore.SyncDirectory(Path.GetDirectoryName(target)!);
            checkpoint?.Invoke($"restored:{Path.GetFileName(file.Path)}");
        }
    }

    /// <summary>Finishes or undoes what an interrupted run left. Returns why it couldn't yet, or null.</summary>
    public static string? Recover(GameInfo game, CacheApplyOptions? options = null)
    {
        var o = options ?? new CacheApplyOptions();
        if (!Backups(game.RawId).Any(d => ReadManifest(d) is not { State: Applied })) return null;
        using var gate = TryGate(game);
        if (gate == null) return $"'{game.Name}' is busy: a compile or another change to its cache is in progress";
        return RecoverLocked(game, o);
    }

    static string? RecoverLocked(GameInfo game, CacheApplyOptions o)
    {
        try
        {
            foreach (var dir in Backups(game.RawId).ToList())
            {
                var m = ReadManifest(dir);
                if (m?.State == Applied) continue;
                // no manifest: interrupted before the game's folder was touched (one that exists but can't be read is kept)
                if (m == null)
                {
                    if (!File.Exists(Path.Combine(dir, ManifestName))) Directory.Delete(dir, recursive: true);
                    continue;
                }
                if (m.State == Preparing)
                {
                    RemoveTemps(m);
                    Directory.Delete(dir, recursive: true);
                    continue;
                }
                if (!Directory.Exists(m.GameCache)) return $"{m.GameCache} isn't available";
                if ((BlockReason(game, o) ?? FilesInUse(m.Files.Select(f => Abs(m, f)), o)) is { } reason)
                    return reason;
                RemoveTemps(m);
                if (m.State == Undoing)
                {
                    Restore(dir, m, m.Files);
                    Directory.Delete(dir, recursive: true);
                    continue;
                }

                var now = m.Files.ToDictionary(f => Abs(m, f), f => Hash(Abs(m, f)));
                if (m.Files.All(f => now[Abs(m, f)] == f.After)) WriteManifest(dir, m with { State = Applied });
                else if (m.Files.All(f => now[Abs(m, f)] == f.Before)) Directory.Delete(dir, recursive: true);
                else if (m.Files.All(f => now[Abs(m, f)] == f.After || now[Abs(m, f)] == f.Before) || !Coherent(m))
                {
                    Restore(dir, m, m.Files);
                    Directory.Delete(dir, recursive: true);
                }
                else WriteManifest(dir, m with { State = Applied });   // used since and still readable: left as it is
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return e.Message; }
    }

    static bool Coherent(Manifest m)
    {
        try
        {
            foreach (var dir in m.Files.Select(f => Path.GetDirectoryName(Abs(m, f))!).Distinct())
                if (FozDb.Exists(dir)) FozDb.Read(dir);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public static CacheApplyResult Add(GameInfo game, CacheApplyOptions? options = null) => Apply(game, "add", options ?? new());

    public static CacheApplyResult Replace(GameInfo game, CacheApplyOptions? options = null) => Apply(game, "replace", options ?? new());

    /// <summary>Why <paramref name="dir"/> can't be used as --from, or null.</summary>
    public static string? SourceProblem(GameInfo game, string dir)
    {
        if (!Directory.Exists(Path.Combine(dir, FozFolder))) return $"{dir} has no {FozFolder} folder";
        if (!File.Exists(Path.Combine(dir, "shaderless_runtime.stamp"))) return $"{dir} wasn't compiled by Shaderless (no shaderless_runtime.stamp)";
        return AppPaths.GetCanonicalPath(dir) == AppPaths.GetCanonicalPath(GameCachePath(game)) ? $"{dir} is the game's own cache" : null;
    }

    static CacheApplyResult Apply(GameInfo game, string kind, CacheApplyOptions o)
    {
        static CacheApplyResult Refused(string why) => new(CacheApplyStatus.Refused, why.TrimEnd('.') + ". Nothing was changed.");

        if (!Applies(game, mesa: true)) return Refused("Only a native Steam game on Mesa has a separate compiled cache");
        if (o.From != null && SourceProblem(game, o.From) is { } sourceProblem) return Refused(sourceProblem);
        using var gate = TryGate(game);
        if (gate == null) return Refused($"'{game.Name}' is busy: a compile or another change to its cache is in progress");
        if (RecoverLocked(game, o) is { } pending) return Refused($"An interrupted change couldn't be undone yet: {pending}");
        if (BlockReason(game, o) is { } blocked) return Refused(blocked);

        string source = o.From ?? PathFor(game.RawId), cache = GameCachePath(game);
        string backup = Path.Combine(BackupRoot(game.RawId), DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff"));
        Manifest? manifest = null;
        try
        {
            var diff = Diff(source, cache);
            if (diff.Count == 0) return new(CacheApplyStatus.Nothing, "Nothing is compiled for this game yet.");
            long added = diff.Sum(d => (long)d.New.Count), lost = diff.Sum(d => d.OnlyGame);
            var changed = diff.Where(d => kind == "add" ? d.New.Count > 0 : d.New.Count > 0 || d.OnlyGame > 0).ToList();
            if (changed.Count == 0)
                return new(CacheApplyStatus.Nothing, "Nothing new: the game already has all of these.");
            if (kind == "add" && added > o.LargeAddThreshold && !o.Yes)
                return new(CacheApplyStatus.NeedsConfirmation,
                    $"Adding {added:N0} shaders makes the cache index much larger, which may slow down the game's start.");
            if (kind == "replace" && !o.Yes)
                return new(CacheApplyStatus.NeedsConfirmation, $"Replace swaps the game's cache for the compiled one: the game would lose " +
                    $"{lost:N0} shaders and gain {added:N0}.");

            string[] names = [FozDb.DataName, FozDb.IndexName];   // data is always written first
            var files = changed.SelectMany(d => names.Select(n => Path.Combine(d.TargetDir, n))).ToList();
            if (FilesInUse(files, o) is { } inUse) return Refused(inUse);
            foreach (var d in changed)
                if (File.Exists(Path.Combine(d.TargetDir, FozDb.DataName)) != File.Exists(Path.Combine(d.TargetDir, FozDb.IndexName)))
                    return Refused($"{d.TargetDir} has only one of the two cache files");

            long existing = files.Sum(f => File.Exists(f) ? new FileInfo(f).Length : 0);
            long incoming = changed.Sum(d => kind == "add"
                ? d.New.Sum(r => r.PayloadSize + 120L)
                : names.Sum(n => new FileInfo(Path.Combine(d.SourceDir, n)).Length));
            const long margin = 64L * 1024 * 1024;
            Directory.CreateDirectory(backup);
            Directory.CreateDirectory(cache);
            // both on one disk in the worst case: the backup, then the temporary copies
            if (o.FreeSpace(cache) < existing + incoming + margin || o.FreeSpace(backup) < existing + margin)
            {
                Directory.Delete(backup);
                return Refused("Not enough free disk space for the backup and the new files");
            }

            var stamps = files.ToDictionary(f => f, Stamp);
            manifest = new(1, kind, Preparing, cache,
                [.. files.Select(f => new BackupFile(Path.GetRelativePath(cache, f), File.Exists(f), null, null))]);
            WriteManifest(backup, manifest);
            var entries = new List<BackupFile>();
            foreach (var f in manifest.Files)
            {
                if (!f.Existed) { entries.Add(f); continue; }
                string target = Path.Combine(cache, f.Path), copy = Path.Combine(backup, "files", f.Path);
                CopyDurably(target, copy);
                string hash = Hash(copy)!;
                if (hash != Hash(target)) throw new IOException($"the backup of {target} doesn't match it");
                entries.Add(f with { Before = hash });
            }
            o.Checkpoint?.Invoke("backup");

            var renames = new List<(string Tmp, string Target)>();
            for (int i = 0; i < changed.Count; i++)
            {
                var d = changed[i];
                Directory.CreateDirectory(d.TargetDir);
                string data = Path.Combine(d.TargetDir, FozDb.DataName), index = Path.Combine(d.TargetDir, FozDb.IndexName);
                string dataTmp = Temp(data), indexTmp = Temp(index);
                long expected;
                if (kind == "add")
                {
                    expected = (FozDb.Exists(d.TargetDir) ? FozDb.Read(d.TargetDir).Count : 0) + d.New.Count;
                    FozDb.WriteAppended(d.TargetDir, d.SourceDir, d.New, dataTmp, indexTmp);
                }
                else
                {
                    // the entries read by the comparison: a partial tail of the source is left out
                    var records = d.Source;
                    expected = records.Count;
                    CopyDurably(Path.Combine(d.SourceDir, FozDb.DataName), dataTmp);
                    CopyDurably(Path.Combine(d.SourceDir, FozDb.IndexName), indexTmp);
                    FozDb.Read(dataTmp, indexTmp, tolerateTornTail: true, verifyPayloads: true, out long valid);
                    using var trim = new FileStream(indexTmp, FileMode.Open, FileAccess.Write);
                    trim.SetLength(valid);
                }
                if (FozDb.Read(dataTmp, indexTmp, false, false, out _).Count != expected)
                    throw new IOException($"the new cache for {d.TargetDir} doesn't hold what it should");
                foreach (var (tmp, target) in new[] { (dataTmp, data), (indexTmp, index) })
                {
                    renames.Add((tmp, target));
                    string relative = Path.GetRelativePath(cache, target);
                    int at = entries.FindIndex(e => e.Path == relative);
                    entries[at] = entries[at] with { After = Hash(tmp) };
                }
                o.Checkpoint?.Invoke($"tmp:{i}");
            }

            // the game may have been started while the copies were written
            if ((BlockReason(game, o) ?? FilesInUse(files, o) ??
                    (files.Any(f => Stamp(f) != stamps[f]) ? "the game's cache changed meanwhile" : null)) is { } late)
            {
                RemoveTemps(manifest);
                Directory.Delete(backup, recursive: true);
                return Refused(late);
            }

            manifest = manifest with { State = Applying, Files = entries };
            WriteManifest(backup, manifest);
            o.Checkpoint?.Invoke("journal");
            foreach (var (tmp, target) in renames)
            {
                File.Move(tmp, target, overwrite: true);
                OfflineSessionStore.SyncDirectory(Path.GetDirectoryName(target)!);
                o.Checkpoint?.Invoke($"renamed:{Path.GetFileName(target)}");
            }
            WriteManifest(backup, manifest with { State = Applied });
            o.Checkpoint?.Invoke("applied");
            _comparisons.Clear();
            TrimBackups(game.RawId);

            return new(CacheApplyStatus.Done, kind == "add"
                ? $"Added {added:N0} shaders to the game's cache."
                : $"Replaced the game's cache: {added:N0} gained, {lost:N0} removed.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            string undone = "Nothing was changed.";
            try
            {
                if (manifest != null)
                {
                    RemoveTemps(manifest);
                    if (manifest.State == Applying) Restore(backup, manifest, manifest.Files);
                }
                if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true);
            }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException)
            {
                undone = $"The change couldn't be undone yet ({again.Message}); it will be on the next run.";
            }
            return new(CacheApplyStatus.Failed, $"{e.Message.TrimEnd('.')}. {undone}");
        }
    }

    static void TrimBackups(string key)
    {
        foreach (var old in Backups(key).Where(d => ReadManifest(d)?.State == Applied).Skip(BackupsKept).ToList())
            Directory.Delete(old, recursive: true);
    }

    /// <summary>Before Shaderless removes files of a cache the game reads (a compile that starts from scratch): moves them to
    /// <c>cache-backups/&lt;key&gt;/&lt;date&gt;/files</c>, with the same manifest as Add and Replace, so nothing is deleted
    /// without a copy. Files under <paramref name="cacheRoot"/> keep their relative path; others are kept under their own folder.
    /// Returns an error, with the files untouched, or null. Only the last two backups are kept.</summary>
    internal static string? MoveToBackup(string key, string cacheRoot, IEnumerable<string> paths, Func<string, long>? freeSpace = null,
        Action<string>? checkpoint = null)
    {
        freeSpace ??= p => new DriveInfo(p).AvailableFreeSpace;
        string backup = Path.Combine(BackupRoot(key), DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff"));
        try
        {
            var existing = paths.Where(File.Exists).Distinct(StringComparer.Ordinal).ToList();
            if (existing.Count == 0) return null;
            long total = existing.Sum(f => new FileInfo(f).Length);
            Directory.CreateDirectory(backup);
            // a move across disks copies first: the worst case is the whole size once more
            if (freeSpace(backup) < total + 64L * 1024 * 1024)
            {
                Directory.Delete(backup);
                return $"Not enough free disk space ({total / 1048576:N0} MB) to keep a backup of the game's shader cache in " +
                       $"{BackupRoot(key)}; nothing was removed. Free some space or delete older backups there";
            }

            string root = Path.TrimEndingDirectorySeparator(cacheRoot);
            var entries = existing.Select(f =>
                f.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    ? new BackupFile(Path.GetRelativePath(root, f), true, Hash(f), null)
                    : new BackupFile(Path.GetFileName(f), true, Hash(f), null, Path.GetDirectoryName(f))).ToList();
            var manifest = new Manifest(1, "reset", Preparing, root, entries);
            WriteManifest(backup, manifest);
            checkpoint?.Invoke("manifest");
            // from here on files leave their folder: an interruption is finished or undone by Recover
            manifest = manifest with { State = Applying };
            WriteManifest(backup, manifest);
            checkpoint?.Invoke("journal");
            foreach (var f in entries)
            {
                string from = Abs(manifest, f), to = Path.Combine(backup, Stored(f));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                try { File.Move(from, to); }
                catch (IOException) when (File.Exists(from))
                {
                    CopyDurably(from, to);
                    if (Hash(to) != f.Before) throw new IOException($"the backup of {from} doesn't match it");
                    File.Delete(from);
                }
                checkpoint?.Invoke($"moved:{Path.GetFileName(from)}");
            }
            foreach (var dir in entries.Select(f => Path.GetDirectoryName(Path.Combine(backup, Stored(f)))!).Distinct())
                OfflineSessionStore.SyncDirectory(dir);
            WriteManifest(backup, manifest with { State = Applied });
            TrimBackups(key);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // what was moved goes back; if that fails too, Recover finishes it
            try
            {
                if (ReadManifest(backup) is { State: Applying } m)
                {
                    Restore(backup, m, m.Files);
                    Directory.Delete(backup, recursive: true);
                }
                else if (Directory.Exists(backup) && ReadManifest(backup) is not { State: Applied }) Directory.Delete(backup, recursive: true);
            }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException) { }
            return $"Couldn't back up the game's shader cache before removing it ({e.Message.TrimEnd('.')}); nothing was removed";
        }
    }

    static (long, long) Stamp(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? (info.Length, info.LastWriteTimeUtc.Ticks) : (-1, 0);
    }

    /// <summary>Puts back what the last Add or Replace changed.</summary>
    public static CacheApplyResult Undo(GameInfo game, CacheApplyOptions? options = null)
    {
        var o = options ?? new CacheApplyOptions();
        static CacheApplyResult Refused(string why) => new(CacheApplyStatus.Refused, why.TrimEnd('.') + ". Nothing was changed.");

        using var gate = TryGate(game);
        if (gate == null) return Refused($"'{game.Name}' is busy: a compile or another change to its cache is in progress");
        if (RecoverLocked(game, o) is { } pending) return Refused($"An interrupted change couldn't be undone yet: {pending}");
        if (LatestApplied(game.RawId) is not var (dir, m)) return new(CacheApplyStatus.Nothing, "There is nothing to undo.");
        if (!Directory.Exists(m.GameCache)) return Refused($"{m.GameCache} isn't available");
        var files = m.Files.Select(f => Abs(m, f)).ToList();
        if ((BlockReason(game, o) ?? FilesInUse(files, o)) is { } blocked) return Refused(blocked);
        try
        {
            if (!o.Yes && m.Files.Any(f => Hash(Abs(m, f)) != f.After))
                return new(CacheApplyStatus.NeedsConfirmation,
                    "The game's cache changed since it was applied: undoing also throws away what was added after that.");
            if (m.Files.Any(f => f.Existed && Hash(Path.Combine(dir, Stored(f))) != f.Before))
                return Refused($"The backup in {dir} is damaged");
            WriteManifest(dir, m with { State = Undoing });
            o.Checkpoint?.Invoke("undoing");
            Restore(dir, m, m.Files, o.Checkpoint);
            Directory.Delete(dir, recursive: true);
            _comparisons.Clear();
            return new(CacheApplyStatus.Done, "The game's cache is back to what it was.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new(CacheApplyStatus.Failed, $"{e.Message.TrimEnd('.')}. The undo will be finished on the next run.");
        }
    }
}
