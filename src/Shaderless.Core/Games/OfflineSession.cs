using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Shaderless.Core.Models;

namespace Shaderless.Core.Games;

/// <summary>&lt;DataDir&gt;/offline/&lt;appid&gt;/request.json: asks the Steam wrapper to open an offline session.</summary>
public sealed record OfflineRequest(
    string AppId, string GameId, string InstallPath, string? PrefixPath, string CliPath, DateTimeOffset CreatedAt)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(120);

    /// <summary>Older than <see cref="Lifetime"/>, or dated in the future (the clock was moved back).</summary>
    public bool IsExpired(TimeProvider? clock = null)
    {
        var age = (clock ?? TimeProvider.System).GetUtcNow() - CreatedAt;
        return age > Lifetime || age < TimeSpan.FromSeconds(-5);
    }
}

/// <summary>One file of the install folder as it was before the session. <paramref name="Path"/> is relative, with '/'.
/// A symbolic link is recorded as itself (<paramref name="LinkTarget"/>, size -1), never followed.</summary>
public sealed record OfflineFileEntry(string Path, long Size, long MtimeTicks, string? LinkTarget = null);

public static class OfflineSessionState
{
    public const string Preparing = "Preparing", Running = "Running", Cleaning = "Cleaning";
}

/// <summary>session.json: every name the session creates next to the game's exe is listed in <see cref="Created"/> BEFORE
/// the file exists, temporary files included.</summary>
public sealed record OfflineJournal
{
    public const int CurrentVersion = 1;

    public int Version { get; init; } = CurrentVersion;
    public string State { get; init; } = OfflineSessionState.Preparing;
    public string Nonce { get; init; } = "";
    public string InstallPath { get; init; } = "";
    public string ExeDir { get; init; } = "";
    public string BuildId { get; init; } = "";
    public IReadOnlyList<OfflineFileEntry> Original { get; init; } = null!;
    public IReadOnlyList<string> Created { get; init; } = null!;
    public IReadOnlyDictionary<string, string> Hashes { get; init; } = null!;
    /// <summary>The game's entry as resolved when the session opened (5.10), so that nothing changed later (the option, an
    /// update, the settings.json) stops the cleanup. Null in a journal of a catalog game written before that.</summary>
    public OfflineEacGame? Entry { get; init; }

    /// <summary>The entry this session was opened with.</summary>
    public OfflineEacGame? EntryFor(string appId) => Entry ?? OfflineEacCatalog.Find(appId);
}

/// <summary>A journal that exists: <see cref="Journal"/> when it is usable, otherwise <see cref="Problem"/> says why.
/// Both null: there is no journal.</summary>
public sealed record OfflineJournalRead(OfflineJournal? Journal, string? Problem)
{
    public bool Exists => Journal != null || Problem != null;
}

/// <summary>The names a session puts next to the game's exe.</summary>
public static class OfflineSessionNames
{
    public const string Recording = "shaderless.db", Log = "shaderless.log", Creates = "shaderless_creates.csv";
    public static readonly IReadOnlyList<string> ProxyDlls = ["d3d12.dll", "dxgi.dll"];
    /// <summary>What the native recorder writes by itself: the preparation must list these in created[] too.</summary>
    public static readonly IReadOnlyList<string> RecorderOutputs = [Recording, Log, Creates];

    /// <summary>The only temporary name a session may use: the nonce in it makes it ours even when truncated.</summary>
    public static string Temp(string name, string nonce) => $"{name}.{nonce}.tmp";

    /// <summary>Ours by name alone, for a name listed in the journal: the preparation refuses names that already exist.</summary>
    public static bool IsOwnedByName(string name, string nonce) =>
        name.Contains(nonce, StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("shaderless.", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(Creates, StringComparison.OrdinalIgnoreCase);

    public static bool IsProxyDll(string name) => ProxyDlls.Contains(name, StringComparer.OrdinalIgnoreCase);

    public static bool IsSimpleName(string? name) =>
        !string.IsNullOrEmpty(name) && name is not ("." or "..") && name.IndexOfAny(['/', '\\', '\0']) < 0;

    public static string HashFile(string path)
    {
        using var f = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(f));
    }
}

/// <summary>What the preparation records and the cleanup compares against.</summary>
public static class OfflineSnapshot
{
    /// <summary>Every file and link under <paramref name="installPath"/>, without following links. Throws when any folder
    /// can't be listed: a partial list is never returned.</summary>
    public static IReadOnlyList<OfflineFileEntry> Take(string installPath)
    {
        var entries = new List<OfflineFileEntry>();
        var folders = new Stack<(DirectoryInfo Dir, string Prefix)>();
        folders.Push((new DirectoryInfo(installPath), ""));
        while (folders.TryPop(out var folder))
            foreach (var info in folder.Dir.EnumerateFileSystemInfos())
            {
                string relative = folder.Prefix + info.Name;
                if (info.LinkTarget is { } target) entries.Add(new(relative, -1, 0, target));
                else if (info is DirectoryInfo sub) folders.Push((sub, relative + "/"));
                else entries.Add(new(relative, ((FileInfo)info).Length, info.LastWriteTimeUtc.Ticks));
            }
        return entries;
    }

    /// <summary>Steam's build id of the install (&lt;library&gt;/steamapps/common/&lt;folder&gt;), "" when unknown.</summary>
    public static string ReadBuildId(string installPath, string appId)
    {
        try
        {
            var steamapps = Directory.GetParent(Path.TrimEndingDirectorySeparator(installPath))?.Parent?.FullName;
            if (steamapps == null) return "";
            string manifest = File.ReadAllText(Path.Combine(steamapps, $"appmanifest_{appId}.acf"));
            return Regex.Match(manifest, @"""buildid""\s+""(\d+)""").Groups[1].Value;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }
}

/// <summary>State files under &lt;DataDir&gt;/offline/&lt;appid&gt;/.</summary>
public static class OfflineSessionStore
{
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    public static string Root => Path.Combine(AppPaths.DataDir, "offline");
    public static string StateDir(string appId) => Path.Combine(Root, RequireAppId(appId));
    public static string JournalPath(string appId) => Path.Combine(StateDir(appId), "session.json");
    public static string RequestPath(string appId) => Path.Combine(StateDir(appId), "request.json");
    /// <summary>The entry an untested game was resolved to when the request was made: what a cleanup falls back to when the
    /// journal can't be read.</summary>
    public static string EntryPath(string appId) => Path.Combine(StateDir(appId), "entry.json");
    public static string LockPath(string appId) => Path.Combine(StateDir(appId), "lock");
    /// <summary>Held by the Steam wrapper (flock) from before the preparation until it exits; the game inherits it.</summary>
    public static string WrapperLockPath(string appId) => Path.Combine(StateDir(appId), "wrapper.lock");
    /// <summary>Where the wrapper moves the request it is about to prepare, until the journal exists.</summary>
    public static string TakenRequestPath(string appId) => Path.Combine(StateDir(appId), "request.taken.json");
    /// <summary>Held while a catalog game is being compiled, so no session starts under a compile.</summary>
    public static string CompileLockPath(string appId) => Path.Combine(StateDir(appId), "compile.lock");
    /// <summary>Where a session's log, and a recording that couldn't be imported, are kept.</summary>
    public static string SessionFilesDir(string gameId) => Path.Combine(RecorderManager.GameDir(gameId), "offline-session");

    public static bool IsValidAppId(string? appId) => !string.IsNullOrEmpty(appId) && appId.All(char.IsAsciiDigit);

    static string RequireAppId(string appId) =>
        IsValidAppId(appId) ? appId : throw new ArgumentException($"'{appId}' is not a Steam AppId");

    public static void WriteEntry(string appId, OfflineEacGame entry) =>
        WriteAtomically(EntryPath(appId), JsonSerializer.SerializeToUtf8Bytes(entry, Json));

    public static void DeleteEntry(string appId)
    {
        try { File.Delete(EntryPath(appId)); }
        catch (DirectoryNotFoundException) { }
    }

    /// <summary>entry.json, or null when there is none or it can't be trusted.</summary>
    public static OfflineEacGame? ReadEntry(string appId)
    {
        try
        {
            var e = JsonSerializer.Deserialize<OfflineEacGame>(File.ReadAllText(EntryPath(appId)), Json);
            return e is { AppId: not null, Exe: not null } && e.AppId == appId && IsCleanRelative(e.Exe) &&
                (e.Launcher == null || IsCleanRelative(e.Launcher)) ? e : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>The entry to clean a game's session with: the journal's, else the catalog's (tested), else entry.json
    /// (written with the request, for the games that aren't).</summary>
    public static OfflineEacGame? SessionEntry(string appId)
    {
        if (!IsValidAppId(appId)) return null;
        return ReadJournal(appId).Journal?.EntryFor(appId) ?? OfflineEacCatalog.Find(appId) ?? ReadEntry(appId);
    }

    static bool IsCleanRelative(string? path) =>
        !string.IsNullOrEmpty(path) && !path.StartsWith('/') && path.IndexOf('\0') < 0 && path.IndexOf('\\') < 0 &&
        !path.Split('/').Any(part => part is "" or "." or "..");

    /// <summary>Catalog ids plus every id that has a state folder.</summary>
    public static IReadOnlyList<string> KnownAppIds()
    {
        var ids = new List<string>(OfflineEacCatalog.All.Select(g => g.AppId));
        if (Directory.Exists(Root))
            ids.AddRange(Directory.EnumerateDirectories(Root).Select(d => Path.GetFileName(d)).Where(IsValidAppId));
        return ids.Distinct().ToList();
    }

    /// <summary>True unless the journal is certainly absent: one that can't be examined counts as pending.</summary>
    public static bool HasJournal(string appId)
    {
        if (!IsValidAppId(appId)) return false;
        try { File.GetAttributes(JournalPath(appId)); return true; }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Exclusion between the app, the CLI and the wrapper (flock). Null: still held after <paramref name="wait"/>.</summary>
    public static IDisposable? TryLock(string appId, TimeSpan wait, TimeProvider? clock = null, Action<TimeSpan>? delay = null)
    {
        clock ??= TimeProvider.System;
        delay ??= Thread.Sleep;
        Directory.CreateDirectory(StateDir(appId));
        long start = clock.GetTimestamp();
        while (true)
        {
            try { return new FileStream(LockPath(appId), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (File.Exists(LockPath(appId)))
            {
                if (clock.GetElapsedTime(start) >= wait) return null;
                delay(TimeSpan.FromMilliseconds(100));
            }
        }
    }

    /// <summary>True while someone holds the flock of <paramref name="path"/> (or it can't be examined).</summary>
    static bool IsLockHeld(string path)
    {
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    public static bool IsWrapperRunning(string appId) => IsLockHeld(WrapperLockPath(appId));

    /// <summary>Null: a compile of this game is running.</summary>
    public static IDisposable? TryCompileLock(string appId)
    {
        Directory.CreateDirectory(StateDir(appId));
        try { return new FileStream(CompileLockPath(appId), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) when (File.Exists(CompileLockPath(appId))) { return null; }
    }

    public static bool IsCompiling(string appId) => IsLockHeld(CompileLockPath(appId));

    /// <summary>A request (waiting, or taken by the wrapper) that hasn't expired.</summary>
    public static bool HasLiveRequest(string appId, TimeProvider? clock = null) =>
        IsValidAppId(appId) && (ReadRequest(appId)?.IsExpired(clock) == false ||
            ReadRequestFile(appId, TakenRequestPath(appId))?.IsExpired(clock) == false);

    public static void WriteRequest(OfflineRequest request) =>
        WriteAtomically(RequestPath(request.AppId), JsonSerializer.SerializeToUtf8Bytes(request, Json));

    /// <summary>Removes the request, waiting or taken.</summary>
    public static void DeleteRequest(string appId)
    {
        foreach (var path in new[] { RequestPath(appId), TakenRequestPath(appId) })
            try { File.Delete(path); }
            catch (DirectoryNotFoundException) { }
    }

    /// <summary>The request, or null when there is none or it can't be read (never an authorization to do anything).</summary>
    public static OfflineRequest? ReadRequest(string appId) => ReadRequestFile(appId, RequestPath(appId));

    public static OfflineRequest? ReadRequestFile(string appId, string path)
    {
        try
        {
            var r = JsonSerializer.Deserialize<OfflineRequest>(File.ReadAllText(path), Json);
            return r is { AppId: not null, GameId: not null, InstallPath: not null, CliPath: not null } && r.AppId == appId ? r : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public static OfflineJournalRead ReadJournal(string appId)
    {
        if (!HasJournal(appId)) return new(null, null);
        try
        {
            var journal = JsonSerializer.Deserialize<OfflineJournal>(File.ReadAllText(JournalPath(appId)), Json);
            return Validate(appId, journal) is { } problem ? new(null, problem) : new(journal, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            return new(null, $"the journal can't be read: {e.Message}");
        }
    }

    /// <summary>Why the journal can't be trusted, or null.</summary>
    static string? Validate(string appId, OfflineJournal? j)
    {
        if (j == null) return "the journal is empty";
        // the initializer's default would hide a missing version
        using (var doc = JsonDocument.Parse(File.ReadAllText(JournalPath(appId))))
            if (!doc.RootElement.TryGetProperty("version", out _)) return "the journal has no version";
        if (j.Version != OfflineJournal.CurrentVersion) return $"unknown journal version {j.Version}";
        if (j.State is not (OfflineSessionState.Preparing or OfflineSessionState.Running or OfflineSessionState.Cleaning))
            return "unknown session state";
        if (j.Nonce is not { Length: 32 } || !j.Nonce.All(char.IsAsciiHexDigit)) return "invalid session nonce";
        if (j.BuildId == null || j.Original == null || j.Created == null || j.Hashes == null) return "the journal is incomplete";
        var game = j.EntryFor(appId);
        if (game == null) return $"AppId {appId} has no entry for an offline session";
        if (game.AppId != appId || !IsCleanRelative(game.Exe) || (game.Launcher != null && !IsCleanRelative(game.Launcher)))
            return "the journal's entry is invalid";
        if (OfflineEacCatalog.Find(appId) is { } tested && game.Tested && game.Exe != tested.Exe) return "the exe doesn't match the catalog";
        if (!game.Tested && !game.Exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return "the journal's entry has no exe";
        if (!IsCleanAbsolute(j.InstallPath) || !IsCleanAbsolute(j.ExeDir)) return "invalid game folder path";
        if (!j.ExeDir.StartsWith(j.InstallPath + "/", StringComparison.Ordinal) ||
            !j.ExeDir[(j.InstallPath.Length + 1)..].Equals(game.ExeRelativeDir, StringComparison.OrdinalIgnoreCase))
            return "the exe folder doesn't match the game's entry";
        if (!j.Created.All(OfflineSessionNames.IsSimpleName) || !j.Hashes.All(h => OfflineSessionNames.IsSimpleName(h.Key) && h.Value != null))
            return "the journal lists a name outside the exe folder";
        if (j.Original.Any(o => o?.Path == null || o.Path.Split('/').Any(part => part is "" or "." or "..")))
            return "invalid original file list";
        return null;
    }

    static bool IsCleanAbsolute(string? path) =>
        !string.IsNullOrEmpty(path) && path.IndexOf('\0') < 0 && Path.IsPathRooted(path) && path.Length > 1 &&
        !path.EndsWith('/') && Path.GetFullPath(path) == path;

    /// <summary>Atomic and on disk before it returns.</summary>
    public static void WriteJournal(string appId, OfflineJournal journal) =>
        WriteAtomically(JournalPath(appId), JsonSerializer.SerializeToUtf8Bytes(journal, Json));

    public static void DeleteJournal(string appId)
    {
        File.Delete(JournalPath(appId));
        foreach (var tmp in Directory.EnumerateFiles(StateDir(appId), "session.json.*.tmp")) File.Delete(tmp);
        SyncDirectory(StateDir(appId));
    }

    static void WriteAtomically(string path, byte[] content)
    {
        string dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
            {
                f.Write(content);
                f.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
            SyncDirectory(dir);
        }
        finally { try { File.Delete(tmp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    [DllImport("libc", EntryPoint = "open")]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", EntryPoint = "fsync")]
    private static extern int Fsync(int fd);
    [DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int fd);

    /// <summary>Makes a rename or removal in <paramref name="dir"/> durable.</summary>
    internal static void SyncDirectory(string dir)
    {
        if (!OperatingSystem.IsLinux()) return;
        int fd = Open(dir, 0 /* O_RDONLY */);
        if (fd < 0) return;
        try { _ = Fsync(fd); }
        finally { _ = Close(fd); }
    }
}

/// <summary>While a journal exists, nothing else in Shaderless writes to that game's folder, launches or compiles it.
/// Without one, each check is a single stat per catalog game.</summary>
public static class OfflineSessionGuard
{
    /// <summary>Why <paramref name="game"/> is blocked, or null.</summary>
    public static string? BlockReason(GameInfo game)
    {
        var pending = Pending(game.Source == GameSource.Steam ? game.RawId : null);
        if (pending.Count == 0) return null;
        string? appId = game.Source == GameSource.Steam && pending.Contains(game.RawId) ? game.RawId
            : pending.FirstOrDefault(id => Covers(id, game.InstallPath) || Covers(id, RecorderManager.ExeDir(game)));
        return appId == null ? null
            : $"'{game.Name}' has a pending offline session: its folder isn't restored yet. " +
              $"Close the game, then run: shaderless-cli offline-cleanup {appId}";
    }

    /// <summary>Why <paramref name="game"/> can't be launched, recorded or compiled: a pending session, or a request that
    /// the Steam wrapper may still take.</summary>
    public static string? LaunchBlockReason(GameInfo game) => BlockReason(game) ??
        (game.Source == GameSource.Steam && OfflineSessionStore.HasLiveRequest(game.RawId)
            ? $"'{game.Name}' is waiting for Steam to open its offline session. Try again in two minutes."
            : null);

    /// <summary>True when <paramref name="dir"/> belongs to a game with a pending session.</summary>
    public static bool IsBlockedFolder(string? dir) => !string.IsNullOrEmpty(dir) && Pending(null).Any(id => Covers(id, dir));

    static List<string> Pending(string? rawId)
    {
        var pending = new List<string>();
        foreach (var id in OfflineSessionStore.KnownAppIds())
            if (OfflineSessionStore.HasJournal(id)) pending.Add(id);
        if (rawId != null && !pending.Contains(rawId) && OfflineSessionStore.HasJournal(rawId)) pending.Add(rawId);
        return pending;
    }

    /// <summary>By the journal's install folder, and by the catalog's exe being in <paramref name="dir"/> (which also
    /// works when the journal is unreadable).</summary>
    static bool Covers(string appId, string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return false;
        try
        {
            if (OfflineSessionStore.ReadJournal(appId).Journal is { } j)
            {
                string install = AppPaths.GetCanonicalPath(j.InstallPath), full = AppPaths.GetCanonicalPath(dir);
                if (full == install || full.StartsWith(install + "/", StringComparison.Ordinal)) return true;
            }
            return OfflineSessionStore.SessionEntry(appId) is { } game && Directory.Exists(dir) &&
                Directory.EnumerateFiles(dir).Any(f => Path.GetFileName(f).Equals(game.ExeName, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }
}
