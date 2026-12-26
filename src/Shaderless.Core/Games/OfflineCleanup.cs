using Shaderless.Core.Drivers;
using Shaderless.Engine.App;
using Shaderless.Engine.Planning;
using Names = Shaderless.Core.Games.OfflineSessionNames;
using Store = Shaderless.Core.Games.OfflineSessionStore;

namespace Shaderless.Core.Games;

public enum OfflineCleanupStatus
{
    /// <summary>There was no session.</summary>
    Nothing,
    /// <summary>The session's files are out and the journal is gone.</summary>
    Cleaned,
    /// <summary>Everything below is still pending.</summary>
    Busy,
    GameActive,
    Unavailable,
    CorruptJournal,
    Blocked,
    Failed,
}

/// <param name="Remaining">What keeps the session pending: names still next to the exe, or changed program files.</param>
public sealed record OfflineCleanupResult(
    string AppId, OfflineCleanupStatus Status, IReadOnlyList<string> Messages, IReadOnlyList<string> Remaining)
{
    public bool Pending => Status is not (OfflineCleanupStatus.Nothing or OfflineCleanupStatus.Cleaned);
}

public sealed record OfflineCleanupOptions
{
    /// <summary>How long to wait for Wine to let go of the game and its files.</summary>
    public TimeSpan Wait { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan LockWait { get; init; } = TimeSpan.FromSeconds(30);
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    public Action<TimeSpan> Delay { get; init; } = Thread.Sleep;
    public string ProcRoot { get; init; } = "/proc";
    /// <summary>The caller is the Steam wrapper (or its child), which holds wrapper.lock itself.</summary>
    public bool FromWrapper { get; init; }
    /// <summary>Tests: called after each step (to interrupt there) and, as "fault:*", inside the fallible ones.</summary>
    internal Action<string>? Checkpoint { get; init; }

    /// <summary>For the app's scans: never waits.</summary>
    public static OfflineCleanupOptions NoWait => new() { Wait = TimeSpan.Zero, LockWait = TimeSpan.Zero };
}

/// <summary>Takes a session's files out of the game folder (docs/offline-eac-session.md, 5.7). Safe to repeat after any
/// interruption. Only names listed in the journal are touched, links are never followed and no process is ever killed.</summary>
public static partial class OfflineCleanup
{
    static readonly string[] ProgramExtensions = [".dll", ".exe", ".asi", ".sys"];
    static readonly string[] LoadedFiles = ["d3d12.dll", "dxgi.dll", "shaderless.armed", "shaderless.ini"];

    /// <summary>Cleans every pending session without waiting. Never throws: it runs at app start and on each scan.</summary>
    public static IReadOnlyList<OfflineCleanupResult> TryCleanAll(OfflineCleanupOptions? options = null)
    {
        var results = new List<OfflineCleanupResult>();
        try
        {
            if (!Directory.Exists(Store.Root)) return results;
            foreach (var appId in Store.KnownAppIds())
                if (Store.HasJournal(appId))
                    results.Add(Clean(appId, options ?? OfflineCleanupOptions.NoWait));
        }
        catch (Exception e) { CrashLogger.LogException(e, "Offline session cleanup"); }
        return results;
    }

    public static OfflineCleanupResult Clean(string appId, OfflineCleanupOptions? options = null)
    {
        var o = options ?? new OfflineCleanupOptions();
        var messages = new List<string>();
        OfflineCleanupResult Result(OfflineCleanupStatus status, params string[] remaining) => new(appId, status, messages, remaining);

        if (!Store.IsValidAppId(appId))
        {
            messages.Add($"'{appId}' is not a Steam AppId");
            return Result(OfflineCleanupStatus.Failed);
        }
        try
        {
            if (!Directory.Exists(Store.StateDir(appId))) return Result(OfflineCleanupStatus.Nothing);
            using var gate = Store.TryLock(appId, o.LockWait, o.Clock, o.Delay);
            if (gate == null)
            {
                messages.Add("another Shaderless process is working on this session");
                return Result(OfflineCleanupStatus.Busy);
            }

            var read = Store.ReadJournal(appId);
            if (!read.Exists)
            {
                RemoveStaleRequests(appId, o);
                return Result(OfflineCleanupStatus.Nothing);
            }
            if (read.Journal is not { } journal)
            {
                messages.Add($"{read.Problem!.TrimEnd('.')}. Nothing was deleted; check {Store.JournalPath(appId)}");
                return Result(OfflineCleanupStatus.CorruptJournal);
            }
            return new Session(appId, journal, o, messages).Run();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            messages.Add(e.Message);
            return Result(OfflineCleanupStatus.Failed);
        }
    }

    static string? WrapperReason(string appId, OfflineCleanupOptions o) =>
        !o.FromWrapper && Store.IsWrapperRunning(appId) ? "the Steam launch of this game is still running" : null;

    /// <summary>An expired request, and one taken by a wrapper that is gone.</summary>
    static void RemoveStaleRequests(string appId, OfflineCleanupOptions o)
    {
        if (Store.ReadRequest(appId)?.IsExpired(o.Clock) == true) File.Delete(Store.RequestPath(appId));
        if (!o.FromWrapper && !Store.IsWrapperRunning(appId) && File.Exists(Store.TakenRequestPath(appId)))
            File.Delete(Store.TakenRequestPath(appId));
    }

    /// <summary>Why the game counts as running, or null. When it can't be told, it is running.</summary>
    internal static string? ActiveReason(OfflineEacGame game, string exeDir, string procRoot)
    {
        var dlls = new List<(string Path, string? Inode)>();
        foreach (var file in Directory.EnumerateFiles(exeDir))
            if (Path.GetFileName(file).Equals("d3d12.dll", StringComparison.OrdinalIgnoreCase))
                dlls.Add((file, ProtonRunner.TryGetLinuxFileIdentity(file, out var id, out _) ? id.Ino.ToString() : null));

        List<string> processes;
        try
        {
            processes = Directory.EnumerateDirectories(procRoot)
                .Where(d => Path.GetFileName(d).All(char.IsAsciiDigit)).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"{procRoot} can't be listed ({e.Message})"; }
        if (processes.Count == 0) return $"no process is visible in {procRoot}";

        foreach (var process in processes)
        {
            string pid = Path.GetFileName(process);
            string argv0;
            try { argv0 = File.ReadAllText(Path.Combine(process, "cmdline")).Split('\0')[0]; }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { continue; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (!Directory.Exists(process)) continue;   // it exited meanwhile
                return $"process {pid} can't be examined ({e.Message})";
            }
            string name = argv0[(argv0.LastIndexOfAny(['/', '\\']) + 1)..];
            if (name.Equals(game.ExeName, StringComparison.OrdinalIgnoreCase)) return $"{game.ExeName} is running (process {pid})";

            if (dlls.Count == 0 || pid == Environment.ProcessId.ToString()) continue;
            try
            {
                foreach (var line in File.ReadLines(Path.Combine(process, "maps")))
                    if (dlls.Any(dll => Maps(line, dll.Path, dll.Inode))) return $"d3d12.dll is loaded by process {pid}";
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Other users' and protected processes hide their maps; only a Wine or Windows one could hold our DLL.
                bool windows = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("wine", StringComparison.OrdinalIgnoreCase) || name.Contains("proton", StringComparison.OrdinalIgnoreCase);
                if (windows && Directory.Exists(process)) return $"process {pid} ({name}) can't be examined";
            }
        }
        return null;
    }

    // addr perms offset dev inode pathname
    static bool Maps(string line, string dll, string? inode)
    {
        var parts = line.Split(' ', 6, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 6) return false;
        string path = parts[5].TrimStart();
        return path.Equals(dll, StringComparison.OrdinalIgnoreCase) ||
            (parts[4] == inode && path.EndsWith("/d3d12.dll", StringComparison.OrdinalIgnoreCase));
    }

    sealed class Session(string appId, OfflineJournal journal, OfflineCleanupOptions o, List<string> messages)
    {
        readonly OfflineEacGame _game = OfflineEacCatalog.Find(appId)!;   // the journal's validation requires it
        string Dir => journal.ExeDir;

        OfflineCleanupResult Result(OfflineCleanupStatus status, params string[] remaining) => new(appId, status, messages, remaining);
        void Step(string name) => o.Checkpoint?.Invoke(name);

        public OfflineCleanupResult Run()
        {
            if (FolderProblem() is { } problem)
            {
                messages.Add($"{problem}. The session stays pending");
                return Result(OfflineCleanupStatus.Unavailable);
            }

            long start = o.Clock.GetTimestamp();
            string? active;
            while (true)
            {
                active = WrapperReason(appId, o) ?? ActiveReason(_game, Dir, o.ProcRoot);
                if (active == null && !Entries(Names.Recording).Concat(Entries(Names.Log)).Any(IsHeld)) break;
                if (o.Clock.GetElapsedTime(start) >= o.Wait) break;
                o.Delay(o.PollInterval);
            }
            if (active != null)
            {
                messages.Add($"{active}. Nothing was touched; close the game and try again");
                return Result(OfflineCleanupStatus.GameActive);
            }
            Step("ready");

            try { Store.WriteJournal(appId, journal with { State = OfflineSessionState.Cleaning }); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                messages.Add($"the journal couldn't be updated ({e.Message}); the game folder is cleaned anyway");
            }
            Step("state");

            var created = journal.Created.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // what a launch loads goes first
            foreach (var name in LoadedFiles)
                if (created.Contains(name, StringComparer.OrdinalIgnoreCase)) Remove(name);
            foreach (var name in created.Where(n => !IsData(n) && !LoadedFiles.Contains(n, StringComparer.OrdinalIgnoreCase)))
                Remove(name);
            foreach (var name in created.Where(n => n.Equals(Names.Recording, StringComparison.OrdinalIgnoreCase)))
                foreach (var file in Entries(name)) ImportRecording(file);
            foreach (var name in created.Where(n => n.Equals(Names.Log, StringComparison.OrdinalIgnoreCase)))
                foreach (var file in Entries(name)) MoveOut(file, "log");

            var left = created.SelectMany(Entries).Select(Path.GetFileName).Distinct().Cast<string>().ToArray();
            if (left.Length > 0)
            {
                messages.Add($"still in {Dir}: {string.Join(", ", left)}");
                return Result(OfflineCleanupStatus.Blocked, left);
            }
            return Compare();
        }

        /// <summary>For a recovery without a journal: the recording is imported, the log kept and the rest deleted.</summary>
        public void Sweep(IReadOnlyList<string> files)
        {
            foreach (var file in files)
            {
                string name = Path.GetFileName(file);
                if (name.Equals(Names.Recording, StringComparison.OrdinalIgnoreCase)) ImportRecording(file);
                else if (name.Equals(Names.Log, StringComparison.OrdinalIgnoreCase)) MoveOut(file, "log");
                else Delete(file);
            }
        }

        static bool IsData(string name) =>
            name.Equals(Names.Recording, StringComparison.OrdinalIgnoreCase) || name.Equals(Names.Log, StringComparison.OrdinalIgnoreCase);

        string? FolderProblem()
        {
            if (!Directory.Exists(journal.InstallPath)) return $"the game folder {journal.InstallPath} isn't available";
            string current = journal.InstallPath;
            foreach (var part in Dir[(current.Length + 1)..].Split('/'))
            {
                var info = new DirectoryInfo(current = Path.Combine(current, part));
                if (info.LinkTarget != null) return $"{current} is a symbolic link, which is never followed";
                if (!info.Exists) return $"the game folder {current} isn't available";
            }
            try { _ = Directory.EnumerateFileSystemEntries(Dir).Count(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"{Dir} can't be listed ({e.Message})"; }
            return null;
        }

        /// <summary>The exe folder's entries with this name, in any case.</summary>
        IReadOnlyList<string> Entries(string name) =>
            Directory.EnumerateFileSystemEntries(Dir)
                .Where(f => Path.GetFileName(f).Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();

        static bool IsLink(string path) => new FileInfo(path).LinkTarget != null;

        bool IsHeld(string file) => !IsLink(file) && RecorderManager.IsFileOpenByExternalProcess(file, o.ProcRoot);

        /// <summary>Deletes a listed name that is certainly the session's. A link is removed itself, never its target.</summary>
        void Remove(string name)
        {
            foreach (var file in Entries(name))
            {
                if (!IsLink(file) && Directory.Exists(file)) messages.Add($"left {file}: it is a folder");
                else if (Names.IsOwnedByName(name, journal.Nonce) || IsOurDll(name, file)) Delete(file);
                else messages.Add($"left {file}: it can't be confirmed as Shaderless's");
            }
        }

        bool IsOurDll(string name, string file)
        {
            if (!Names.IsProxyDll(name) || IsLink(file)) return false;
            if (ShaderEngine.IsOurProxy(file)) return true;
            var hash = journal.Hashes.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
            try { return hash != null && Names.HashFile(file).Equals(hash, StringComparison.OrdinalIgnoreCase); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }

        void Delete(string file)
        {
            try { File.Delete(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                messages.Add($"couldn't delete {file}: {e.Message}");
                return;
            }
            Step($"deleted:{Path.GetFileName(file)}");
        }

        void ImportRecording(string file)
        {
            if (!IsLink(file) && Directory.Exists(file)) return;
            if (IsLink(file) || new FileInfo(file).Length == 0) { Delete(file); return; }
            if (IsHeld(file))
            {
                messages.Add($"{file} is still open in another process: it is kept for the next cleanup");
                return;
            }
            bool imported = false;
            try
            {
                Step("fault:import");
                string store = RecorderManager.RecordingPath(appId);
                Directory.CreateDirectory(Path.GetDirectoryName(store)!);
                using (Recordings.Lock(store, TimeSpan.FromSeconds(10)))
                {
                    Recordings.Merge(store, file, null);
                    // on disk before the only other copy is deleted
                    using (var merged = new FileStream(store, FileMode.Open, FileAccess.ReadWrite)) merged.Flush(flushToDisk: true);
                    Store.SyncDirectory(Path.GetDirectoryName(store)!);
                }
                RecorderManager.InvalidateCountsCache(appId);
                imported = IsWhole(file);
                if (!imported) messages.Add("the recording has an unreadable tail: what could be read was imported");
            }
            catch (Exception e) { messages.Add($"the recording couldn't be imported: {e.Message}"); }
            Step("imported");
            if (imported) Delete(file);
            else MoveOut(file, "db");
        }

        /// <summary>True when every byte of the recording belongs to a record that was read.</summary>
        static bool IsWhole(string file)
        {
            bool compact = PsoDb.IsCompact(file);
            long read = 0;
            foreach (var r in PsoDb.Read(file)) read += 5 + r.Payload.Length;   // a short compact file throws
            return compact || read == new FileInfo(file).Length;
        }

        /// <summary>Copies to the data folder (possibly another filesystem), checks the copy and only then deletes.</summary>
        void MoveOut(string file, string extension)
        {
            if (IsLink(file)) { Delete(file); return; }
            if (Directory.Exists(file) || IsHeld(file)) return;
            string dir = Store.SessionFilesDir(appId);
            string kept;
            try
            {
                Directory.CreateDirectory(dir);
                string hash = Names.HashFile(file);
                kept = Path.Combine(dir, $"shaderless-{journal.Nonce}.{extension}");
                for (int n = 2; File.Exists(kept) && Names.HashFile(kept) != hash; n++)
                    kept = Path.Combine(dir, $"shaderless-{journal.Nonce}-{n}.{extension}");
                if (!File.Exists(kept))
                {
                    string tmp = kept + ".tmp";
                    try
                    {
                        using (var from = File.OpenRead(file))
                        using (var to = File.Create(tmp))
                        {
                            Step("fault:copy");
                            from.CopyTo(to);
                            to.Flush(flushToDisk: true);
                        }
                        if (Names.HashFile(tmp) != hash) throw new IOException("the copy doesn't match");
                        File.Move(tmp, kept);
                    }
                    finally { if (File.Exists(tmp)) File.Delete(tmp); }
                }
                Store.SyncDirectory(dir);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                messages.Add($"couldn't move {file} to {dir} ({e.Message}): it stays until it can be moved");
                return;
            }
            Step($"copied:{extension}");
            if (extension == "db") messages.Add($"the recording is kept at {kept}");
            Delete(file);
        }

        OfflineCleanupResult Compare()
        {
            IReadOnlyList<OfflineFileEntry> now;
            try { now = OfflineSnapshot.Take(journal.InstallPath); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                messages.Add($"the game folder can't be listed ({e.Message}). The session stays pending");
                return Result(OfflineCleanupStatus.Unavailable);
            }
            var before = journal.Original.ToLookup(f => f.Path, StringComparer.OrdinalIgnoreCase);
            var present = now.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var changed = now.Where(f => !before[f.Path].Any(b => b.Size == f.Size && b.MtimeTicks == f.MtimeTicks && b.LinkTarget == f.LinkTarget))
                .Select(f => f.Path).Order().ToList();
            var missing = journal.Original.Where(f => !present.Contains(f.Path)).Select(f => f.Path).Order().ToList();
            var programs = changed.Where(f => ProgramExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)).ToArray();
            var others = changed.Except(programs).ToList();
            if (others.Count > 0) messages.Add($"other new or changed files (left as they are): {Some(others)}");
            if (missing.Count > 0) messages.Add($"files that are gone: {Some(missing)}");

            string buildId = OfflineSnapshot.ReadBuildId(journal.InstallPath, appId);
            bool updated = buildId.Length > 0 && journal.BuildId.Length > 0 && buildId != journal.BuildId;
            if (programs.Length > 0 && !updated)
            {
                messages.Add($"new or changed program files, the game stays blocked: {string.Join(", ", programs)}");
                return Result(OfflineCleanupStatus.Blocked, programs);
            }
            if (updated) messages.Add($"Steam updated the game (build {journal.BuildId} to {buildId})");
            Step("compared");
            Store.DeleteJournal(appId);
            RemoveStaleRequests(appId, o);
            Step("done");
            return Result(OfflineCleanupStatus.Cleaned);
        }

        static string Some(List<string> files) =>
            string.Join(", ", files.Take(20)) + (files.Count > 20 ? $" and {files.Count - 20} more" : "");
    }
}
