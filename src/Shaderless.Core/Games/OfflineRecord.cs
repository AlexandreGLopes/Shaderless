using Shaderless.Core.Models;
using Store = Shaderless.Core.Games.OfflineSessionStore;

namespace Shaderless.Core.Games;

public sealed record OfflineRecordResult(bool Ok, string Message);

public sealed record OfflineRecordOptions
{
    public string ProcRoot { get; init; } = "/proc";
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    public Func<string, bool>? CommandExists { get; init; }
    public Func<GameLaunchSpec, (bool Ok, string? Error)>? ProcessStarter { get; init; }
    internal string? NativeDir { get; init; }
    /// <summary>Tests: the settings to read the untested-games option from; null reads the data folder's.</summary>
    internal AppSettings? Settings { get; init; }
}

/// <summary>What the Offline Record confirmation does: a request in the data folder, then Steam is asked to open the game.
/// Nothing goes into the game's folder here.</summary>
public static class OfflineRecord
{
    /// <summary>The entry (5.10) when this is a game an offline session can be recorded for: a tested one, or with the
    /// option on one whose EasyAntiCheat settings name its exe.</summary>
    public static OfflineEacGame? For(GameInfo game, AppSettings? settings = null) => OfflineEacResolver.Resolve(game, settings);

    public static OfflineRecordResult Start(GameInfo game, string? cliPath, OfflineRecordOptions? options = null)
    {
        var o = options ?? new OfflineRecordOptions();
        OfflineRecordResult No(string message) => new(false, message);
        if (For(game, o.Settings) is not { } entry) return No($"Offline Record isn't available for '{game.Name}'.");
        string appId = entry.AppId;
        try
        {
            if (cliPath == null || !File.Exists(cliPath)) return No("shaderless-cli wasn't found next to Shaderless. Build it too.");
            string install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(game.InstallPath));
            if (!OfflinePrepare.IsNativeSteamInstall(appId, install)) return No($"'{game.Name}' isn't a native Steam install.");
            if (RecorderManager.OfflineRecorderProblem(o.NativeDir) is { } problem) return No(problem);

            using var gate = Store.TryLock(appId, TimeSpan.Zero, o.Clock);
            if (gate == null) return No("Another Shaderless process is working on this game.");
            if (Store.HasJournal(appId)) return No(OfflineSessionGuard.BlockReason(game) ?? "A session is still pending.");
            if (Store.IsWrapperRunning(appId)) return No($"'{game.Name}' is still being launched or running.");
            if (Store.IsCompiling(appId)) return No($"'{game.Name}' is being compiled.");
            string exeDir = Path.GetDirectoryName(Path.Combine(install, entry.Exe))!;
            if (!Directory.Exists(exeDir)) return No($"The game's folder wasn't found: {exeDir}");
            if (OfflineCleanup.ActiveReason(entry, exeDir, o.ProcRoot) is { } active) return No($"{active}. Close the game first.");

            OfflineWrapper.Install(cliPath);
            Store.DeleteRequest(appId);
            // what a cleanup falls back to when the journal can't be read
            if (entry.Tested) Store.DeleteEntry(appId);
            else Store.WriteEntry(appId, entry);
            Store.WriteRequest(new OfflineRequest(appId, game.Id, install, game.PrefixPath, cliPath, o.Clock.GetUtcNow()));
            var (ok, error) = GameLauncher.StartOfflineSession(game, o.CommandExists, o.ProcessStarter);
            if (!ok)
            {
                Store.DeleteRequest(appId);
                Store.DeleteEntry(appId);
                return No($"Steam couldn't be asked to open the game: {error}");
            }
            return new(true, $"Asked Steam to open '{game.Name}' for an offline session.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return No(e.Message);
        }
    }
}

/// <param name="Kind">"pending" (couldn't be cleaned), "active" (game or launch still running), "waiting" (request not yet
/// taken) or "expired" (the request was never taken: the wrapper isn't set up)</param>
public sealed record OfflineSessionInfo(string AppId, string Kind, string Reason, string? Command);

public static class OfflineStatus
{
    /// <summary>What the app shows. Cleans what can be cleaned without waiting, and removes expired requests (reported once).</summary>
    public static IReadOnlyList<OfflineSessionInfo> Read(string? cliPath, OfflineCleanupOptions? options = null)
    {
        var o = options ?? OfflineCleanupOptions.NoWait;
        var list = new List<OfflineSessionInfo>();
        string cli = cliPath is null ? "shaderless-cli" : $"\"{cliPath}\"";
        try
        {
            foreach (var appId in OfflineSessionStore.KnownAppIds())
            {
                if (OfflineSessionStore.HasJournal(appId))
                {
                    var result = OfflineCleanup.Clean(appId, o);
                    if (!result.Pending) continue;
                    bool active = result.Status is OfflineCleanupStatus.GameActive or OfflineCleanupStatus.Busy;
                    list.Add(new(appId, active ? "active" : "pending", string.Join(". ", result.Messages),
                        $"{cli} {(active ? "offline-cleanup" : "offline-recover")} {appId}"));
                }
                else if (OfflineSessionStore.ReadRequest(appId) is { } request)
                {
                    if (!request.IsExpired(o.Clock)) list.Add(new(appId, "waiting", "Waiting for Steam to open the game.", null));
                    else
                    {
                        File.Delete(OfflineSessionStore.RequestPath(appId));
                        list.Add(new(appId, "expired", "The offline session never started: the Steam wrapper didn't run. " +
                            "Check the game's launch options.", null));
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { CrashLogger.LogException(e, "Offline session status"); }
        return list;
    }
}
