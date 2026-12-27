using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Shaderless.Core.Models;
using Shaderless.Engine.App;
using Names = Shaderless.Core.Games.OfflineSessionNames;
using Store = Shaderless.Core.Games.OfflineSessionStore;

namespace Shaderless.Core.Games;

/// <param name="Ended">no session is left pending</param>
public sealed record OfflineRecoverResult(string AppId, bool Ended, IReadOnlyList<string> Messages);

public sealed record OfflineRecoverOptions
{
    public OfflineCleanupOptions Cleanup { get; init; } = new() { Wait = TimeSpan.Zero, LockWait = TimeSpan.FromSeconds(10) };
    /// <summary>The install folder Steam reports for an AppId, used only when the journal can't be read.</summary>
    public Func<string, string?> FindInstall { get; init; } = SteamInstall;

    static string? SteamInstall(string appId) => new SteamLinuxSource().DiscoverGamesAsync().GetAwaiter().GetResult()
        .FirstOrDefault(g => g.Source == GameSource.Steam && !g.IsFlatpak && g.Id == appId)?.InstallPath;
}

/// <summary>Section 5.9: the explicit way out of a session the cleanup can't end. Without <c>apply</c> nothing changes.</summary>
public static partial class OfflineCleanup
{
    public static OfflineRecoverResult Recover(string appId, bool apply, OfflineRecoverOptions? options = null)
    {
        var o = options ?? new OfflineRecoverOptions();
        var messages = new List<string>();
        OfflineRecoverResult Result(bool ended) => new(appId, ended, messages);

        if (!Store.IsValidAppId(appId) || Store.SessionEntry(appId) is not { } game)
        {
            messages.Add($"'{appId}' is not a game of the offline catalog, and has no offline session state");
            return Result(false);
        }
        try
        {
            if (!Store.HasJournal(appId))
            {
                messages.Add("there is no pending session");
                return Result(true);
            }
            var read = Store.ReadJournal(appId);
            return read.Journal is { } journal
                ? RecoverSession(appId, game, journal, apply, o, messages)
                : RecoverCorrupt(appId, game, read.Problem!, apply, o, messages);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            messages.Add(e.Message);
            return Result(false);
        }
    }

    static OfflineRecoverResult RecoverSession(string appId, OfflineEacGame game, OfflineJournal journal, bool apply,
        OfflineRecoverOptions o, List<string> messages)
    {
        OfflineRecoverResult Result(bool ended) => new(appId, ended, messages);

        if (!Directory.Exists(journal.InstallPath))
            return RecoverUninstalled(appId, journal, apply, o, messages);
        if (!Directory.Exists(journal.ExeDir))
        {
            messages.Add($"{journal.ExeDir} isn't available: nothing can be checked, the session stays pending");
            return Result(false);
        }
        if ((WrapperReason(appId, o.Cleanup) ?? ActiveReason(game, journal.ExeDir, o.Cleanup.ProcRoot)) is { } active)
        {
            messages.Add($"{active}. Close the game and try again");
            return Result(false);
        }

        if (!apply)
        {
            messages.Add($"session in {journal.ExeDir} ({journal.State})");
            foreach (var file in Listed(journal))
                messages.Add(IsThirdPartyDll(journal, file)
                    ? $"not Shaderless's, would be left there: {file}"
                    : $"would be removed or moved to the data folder: {file}");
            var before = journal.Original.ToLookup(f => f.Path, StringComparer.OrdinalIgnoreCase);
            var changed = OfflineSnapshot.Take(journal.InstallPath)
                .Where(f => Path.GetExtension(f.Path).ToLowerInvariant() is ".dll" or ".exe" or ".asi" or ".sys")
                .Where(f => !before[f.Path].Any(b => b.Size == f.Size && b.MtimeTicks == f.MtimeTicks && b.LinkTarget == f.LinkTarget))
                .Select(f => f.Path).Where(p => !journal.Created.Contains(p[(p.LastIndexOf('/') + 1)..], StringComparer.OrdinalIgnoreCase))
                .Order().ToList();
            if (changed.Count > 0) messages.Add($"new or changed program files that would be accepted: {string.Join(", ", changed)}");
            messages.Add("Nothing was changed. Run again with --yes to accept this state and end the session.");
            return Result(false);
        }

        var cleanup = Clean(appId, o.Cleanup);
        messages.AddRange(cleanup.Messages);
        if (!cleanup.Pending) return Result(true);
        if (cleanup.Status != OfflineCleanupStatus.Blocked) return Result(false);

        using var gate = Store.TryLock(appId, o.Cleanup.LockWait, o.Cleanup.Clock, o.Cleanup.Delay);
        if (gate == null)
        {
            messages.Add("another Shaderless process is working on this session");
            return Result(false);
        }
        var left = Listed(journal).Where(f => !IsThirdPartyDll(journal, f)).ToList();
        if (left.Count > 0)
        {
            messages.Add($"these files of the session are still there, so it stays pending: {string.Join(", ", left)}");
            return Result(false);
        }
        foreach (var file in Listed(journal)) messages.Add($"left as it is, not Shaderless's: {file}");
        Store.DeleteJournal(appId);
        Store.DeleteRequest(appId);
        messages.Add("the game folder was accepted as it is and the session ended");
        return Result(true);
    }

    /// <summary>What the exe folder still holds under a name of created[].</summary>
    static IReadOnlyList<string> Listed(OfflineJournal journal) =>
        Directory.EnumerateFileSystemEntries(journal.ExeDir)
            .Where(f => journal.Created.Contains(Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)).Order().ToList();

    static bool IsThirdPartyDll(OfflineJournal journal, string file)
    {
        string name = Path.GetFileName(file);
        if (!Names.IsProxyDll(name) || Directory.Exists(file) || new FileInfo(file).LinkTarget != null) return false;
        if (ShaderEngine.IsOurProxy(file)) return false;
        var hash = journal.Hashes.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
        // an unreadable file can't be confirmed as anyone's
        return hash == null || !Names.HashFile(file).Equals(hash, StringComparison.OrdinalIgnoreCase);
    }

    static OfflineRecoverResult RecoverUninstalled(string appId, OfflineJournal journal, bool apply,
        OfflineRecoverOptions o, List<string> messages)
    {
        OfflineRecoverResult Result(bool ended) => new(appId, ended, messages);
        // <library>/steamapps/common/<folder>: the library must be there, or a disk that isn't mounted would count
        var steamapps = Directory.GetParent(journal.InstallPath)?.Parent?.FullName;
        if (steamapps == null || Path.GetFileName(steamapps) != "steamapps" || !Directory.Exists(steamapps) ||
            File.Exists(journal.InstallPath) || new FileInfo(journal.InstallPath).LinkTarget != null ||
            Directory.EnumerateFileSystemEntries(steamapps)
                .Any(f => Path.GetFileName(f).Equals($"appmanifest_{appId}.acf", StringComparison.OrdinalIgnoreCase)))
        {
            messages.Add($"{journal.InstallPath} isn't available, but Steam doesn't show the game as uninstalled " +
                "(the disk may be missing). The session stays pending");
            return Result(false);
        }
        if (Store.IsWrapperRunning(appId))
        {
            messages.Add("the Steam launch of this game is still running");
            return Result(false);
        }
        if (!apply)
        {
            messages.Add($"the game was uninstalled ({journal.InstallPath} and its appmanifest are gone)");
            messages.Add("Nothing was changed. Run again with --yes to end the session.");
            return Result(false);
        }
        using var gate = Store.TryLock(appId, o.Cleanup.LockWait, o.Cleanup.Clock, o.Cleanup.Delay);
        if (gate == null) return Result(false);
        Store.DeleteJournal(appId);
        Store.DeleteRequest(appId);
        messages.Add("the game was uninstalled: the session ended");
        return Result(true);
    }

    static readonly Regex TempName = new(@"^(d3d12\.dll|dxgi\.dll|shaderless_creates\.csv|shaderless\..+)\.[0-9a-f]{32}\.tmp$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Without a journal to trust, only names that are Shaderless's by themselves are touched.</summary>
    static OfflineRecoverResult RecoverCorrupt(string appId, OfflineEacGame game, string problem, bool apply,
        OfflineRecoverOptions o, List<string> messages)
    {
        OfflineRecoverResult Result(bool ended) => new(appId, ended, messages);
        messages.Add($"unusable journal: {problem.TrimEnd('.')}");

        var install = o.FindInstall(appId);
        if (install == null || !Directory.Exists(install))
        {
            messages.Add("Steam doesn't show the game installed (a missing disk looks the same). The session stays pending");
            return Result(false);
        }
        install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(install));
        string dir = install;
        foreach (var part in game.ExeRelativeDir.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var info = new DirectoryInfo(dir = Path.Combine(dir, part));
            if (info.LinkTarget != null || !info.Exists)
            {
                messages.Add($"{dir} is missing or is a link. The session stays pending");
                return Result(false);
            }
        }
        if ((WrapperReason(appId, o.Cleanup) ?? ActiveReason(game, dir, o.Cleanup.ProcRoot)) is { } active)
        {
            messages.Add($"{active}. Close the game and try again");
            return Result(false);
        }

        List<string> Ours() => Directory.EnumerateFileSystemEntries(dir).Where(f =>
        {
            string name = Path.GetFileName(f);
            bool link = new FileInfo(f).LinkTarget != null;
            if (!link && Directory.Exists(f)) return false;
            if (name.StartsWith("shaderless.", StringComparison.OrdinalIgnoreCase) ||
                name.Equals(Names.Creates, StringComparison.OrdinalIgnoreCase) || TempName.IsMatch(name)) return true;
            return Names.IsProxyDll(name) && !link && ShaderEngine.IsOurProxy(f);
        }).OrderBy(f => Names.IsProxyDll(Path.GetFileName(f)) ? 0 : 1).ThenBy(f => f, StringComparer.Ordinal).ToList();

        if (!apply)
        {
            messages.Add($"game folder: {dir}");
            foreach (var file in Ours()) messages.Add($"would be removed or moved to the data folder: {file}");
            messages.Add("Nothing was changed. Run again with --yes to remove these and set the journal aside.");
            return Result(false);
        }

        using var gate = Store.TryLock(appId, o.Cleanup.LockWait, o.Cleanup.Clock, o.Cleanup.Delay);
        if (gate == null)
        {
            messages.Add("another Shaderless process is working on this session");
            return Result(false);
        }
        var stand = new OfflineJournal
        {
            Nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
            InstallPath = install, ExeDir = dir, Original = [], Created = [], Hashes = new Dictionary<string, string>(),
        };
        new Session(appId, stand, o.Cleanup, messages).Sweep(Ours());
        var left = Ours();
        if (left.Count > 0)
        {
            messages.Add($"still there, so the session stays pending: {string.Join(", ", left)}");
            return Result(false);
        }

        string keep = Store.SessionFilesDir(appId);
        Directory.CreateDirectory(keep);
        string kept = Path.Combine(keep, $"session-corrupt-{stand.Nonce}.json");
        File.Copy(Store.JournalPath(appId), kept);
        Store.SyncDirectory(keep);
        Store.DeleteJournal(appId);
        Store.DeleteRequest(appId);
        messages.Add($"the unusable journal is kept at {kept}; the session ended");
        return Result(true);
    }
}
