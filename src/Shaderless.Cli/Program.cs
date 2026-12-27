using System.Runtime.InteropServices;
using Shaderless.Core.Drivers;
using Shaderless.Core.Games;
using Shaderless.Core.Models;
using Shaderless.Core.Pipelines;

namespace Shaderless.Cli;

class Program
{
    static async Task<int> Main(string[] args)
    {
        Shaderless.Core.CrashLogger.RegisterGlobalHandlers("shaderless-cli");
        try
        {
            return await RunCliAsync(args);
        }
        catch (Exception ex)
        {
            Shaderless.Core.CrashLogger.LogException(ex, "shaderless-cli Fatal");
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Error.WriteLine($"\nFatal error: {ex.Message}");
            Console.Error.WriteLine($"Full diagnostics saved to: {Shaderless.Core.CrashLogger.CrashLogPath}");
            Console.ResetColor();
            return 1;
        }
    }

    static async Task<int> RunCliAsync(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (args.Length > 0 && (args[0] is "--version" or "-v" or "version"))
        {
            Console.WriteLine($"Shaderless {Shaderless.Core.AppPaths.Version}");
            return 0;
        }
        string command = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
        if (command != "offline-prepare") PrintHeader();
        // the wrapper's own calls don't rewrite it
        if (command is not ("offline-prepare" or "offline-cleanup")) OfflineWrapper.TryInstall();
        if (command is "logs" or "crash-log")
        {
            return ShowCrashLog();
        }
        // before the driver probe: the Steam wrapper runs these and must not be delayed
        if (command == "offline-status")
        {
            return ShowOfflineStatus();
        }
        if (command == "offline-cleanup")
        {
            return CleanOfflineSession(args);
        }
        if (command == "offline-prepare")
        {
            return PrepareOfflineSession(args);
        }
        if (command == "offline-record")
        {
            return await RecordOfflineSessionAsync(args);
        }
        if (command == "offline-recover")
        {
            return RecoverOfflineSession(args);
        }
        if (command is "compile" or "compile-all" or "play" or "launch")
        {
            try { ProtonRunner.RefreshInstalledProtonShaderCacheSettings(); } catch { }
        }

        CompileWork.CleanLeftovers();
        var driverBackend = await DriverDetector.DetectActiveBackendAsync();
        var gameManager = new GameManager();

        switch (command)
        {
            case "status":
            case "driver":
                return await ShowDriverStatusAsync(driverBackend);

            case "list":
            case "scan":
            case "games":
                return await ListGamesAsync(gameManager, driverBackend, args.Skip(1).ToArray());

            case "diagnose":
            case "diag":
                return await ShowDiagnosticsAsync(gameManager, driverBackend);

            case "settings":
                return HandleSettingsCommand(args);

            case "compile":
            {
                bool recordedOnly = args.Skip(1).Any(a =>
                    a.Equals("--recorded-only", StringComparison.OrdinalIgnoreCase) ||
                    a.Equals("-r", StringComparison.OrdinalIgnoreCase));
                bool yes = args.Skip(1).Any(a => a.Equals("--yes", StringComparison.OrdinalIgnoreCase));
                var queryParts = args.Skip(1)
                    .Where(a => !a.Equals("--recorded-only", StringComparison.OrdinalIgnoreCase) &&
                                !a.Equals("--yes", StringComparison.OrdinalIgnoreCase) &&
                                !a.Equals("-r", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (queryParts.Length == 0)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine("Usage: ./run-cli.sh compile <game-id-or-name> [--recorded-only] [--yes]");
                    Console.ResetColor();
                    return 1;
                }
                return await CompileGameAsync(gameManager, driverBackend, string.Join(' ', queryParts), recordedOnly, yes);
            }

            case "cache-compare":
            case "cache-add":
            case "cache-replace":
            case "cache-undo":
                return await CacheCommandAsync(gameManager, driverBackend, command, args.Skip(1).ToArray());

            case "play":
            case "launch":
                if (args.Length < 2)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine("Usage: ./run-cli.sh play <game-id-or-name>");
                    Console.ResetColor();
                    return 1;
                }
                return await PlayGameAsync(gameManager, driverBackend, string.Join(' ', args.Skip(1)));

            case "record":
                if (args.Length < 2)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine("Usage: ./run-cli.sh record <game-id-or-name> [on|off]");
                    Console.ResetColor();
                    return 1;
                }
                return await RecordGameAsync(gameManager, driverBackend, args.Skip(1).ToArray());

            case "compile-all":
                return await CompileAllGamesAsync(gameManager, driverBackend);

            case "clear":
            case "clear-game":
                if (args.Length < 2)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine("Usage: ./run-cli.sh clear <game-id-or-name>");
                    Console.WriteLine("Example: ./run-cli.sh clear cyberpunk");
                    Console.ResetColor();
                    return 1;
                }
                return await ClearGameCacheAsync(gameManager, driverBackend, args[1]);

            case "clear-all":
                return await ClearAllCachesAsync(driverBackend);

            case "clear-cache":
                if (args.Length > 1)
                {
                    if (args[1].Equals("--all", StringComparison.OrdinalIgnoreCase) || args[1].Equals("-a", StringComparison.OrdinalIgnoreCase) || args[1].Equals("all", StringComparison.OrdinalIgnoreCase))
                    {
                        return await ClearAllCachesAsync(driverBackend);
                    }
                    return await ClearGameCacheAsync(gameManager, driverBackend, args[1]);
                }
                return await ClearCacheInteractiveAsync(gameManager, driverBackend);

            case "help":
            default:
                PrintUsage();
                return 0;
        }
    }

    /// <summary>0 only when no session is pending and no request is waiting.</summary>
    static int ShowOfflineStatus()
    {
        bool pending = false;
        foreach (var appId in OfflineSessionStore.KnownAppIds())
        {
            var read = OfflineSessionStore.ReadJournal(appId);
            if (read.Journal is { } journal)
                Console.WriteLine($"{appId}: PENDING session ({journal.State}) in {journal.ExeDir}. Run: offline-cleanup {appId} " +
                    $"(if that can't end it: offline-recover {appId})");
            else if (read.Problem != null)
                Console.WriteLine($"{appId}: PENDING, unusable journal: {read.Problem} ({OfflineSessionStore.JournalPath(appId)}). " +
                    $"Run: offline-recover {appId}");
            var request = OfflineSessionStore.ReadRequest(appId);
            if (request != null)
                Console.WriteLine($"{appId}: {(request.IsExpired() ? "expired request" : "request waiting for the Steam wrapper")}");
            pending |= read.Exists || request?.IsExpired() == false;
        }
        if (!pending) Console.WriteLine("No pending offline session.");
        return pending ? 1 : 0;
    }

    /// <summary>0 only when nothing of the session is left pending.</summary>
    static int CleanOfflineSession(string[] args)
    {
        bool fromWrapper = args.Length == 3 && args[2] == "--from-wrapper";
        string appId = args.Length == 2 || fromWrapper ? args[1] : "";
        if (!OfflineSessionStore.IsValidAppId(appId) ||
            (OfflineSessionStore.SessionEntry(appId) == null && !OfflineSessionStore.HasJournal(appId)))
        {
            Console.WriteLine($"Usage: ./run-cli.sh offline-cleanup <appid>   ({string.Join(", ", OfflineSessionStore.KnownAppIds())})");
            return 1;
        }
        var result = OfflineCleanup.Clean(appId, new OfflineCleanupOptions { FromWrapper = fromWrapper });
        foreach (var message in result.Messages) Console.WriteLine($"  {message}");
        Console.WriteLine($"{appId}: {result.Status}{(result.Pending ? " (still pending)" : "")}");
        return result.Pending ? 1 : 0;
    }

    /// <summary>Shows what is wrong and only with --yes acts on it. 0 only when no session is left pending.</summary>
    static int RecoverOfflineSession(string[] args)
    {
        bool apply = args.Length == 3 && args[2] == "--yes";
        string appId = args.Length == 2 || apply ? args[1] : "";
        if (!OfflineSessionStore.IsValidAppId(appId) || OfflineSessionStore.SessionEntry(appId) == null)
        {
            Console.WriteLine($"Usage: ./run-cli.sh offline-recover <appid> [--yes]   ({string.Join(", ", OfflineSessionStore.KnownAppIds())})");
            return 1;
        }
        var result = OfflineCleanup.Recover(appId, apply);
        foreach (var message in result.Messages) Console.WriteLine($"  {message}");
        Console.WriteLine($"{appId}: {(result.Ended ? "no session pending" : "still pending")}");
        return result.Ended ? 0 : 1;
    }

    /// <summary>Run by the Steam wrapper, which reads the shaderless-session: lines. 0 prepared, 3 expired request.</summary>
    static int PrepareOfflineSession(string[] args)
    {
        // offline-prepare <appid> [--command-exe <path>]...  (5.10: the .exe arguments of Steam's command)
        var commandExes = new List<string>();
        for (int i = 2; i + 1 < args.Length; i += 2)
            if (args[i] == "--command-exe") commandExes.Add(args[i + 1]);
        var result = OfflinePrepare.Run(args.Length >= 2 ? args[1] : "", new OfflinePrepareOptions { CommandExes = commandExes });
        foreach (var message in result.Messages) Console.Error.WriteLine($"  {message}");
        if (result.Status == OfflinePrepareStatus.Prepared)
        {
            Console.WriteLine($"shaderless-session:nonce={result.Nonce}");
            Console.WriteLine($"shaderless-session:launcher={result.Launcher}");
            Console.WriteLine($"shaderless-session:exe={result.Exe}");
            return 0;
        }
        return result.Status == OfflinePrepareStatus.Expired ? 3 : 1;
    }

    static async Task<int> RecordOfflineSessionAsync(string[] args)
    {
        var rest = args.Skip(1).Where(a => a != "--yes").ToArray();
        string query = string.Join(' ', rest);
        var games = (await new SteamLinuxSource().DiscoverGamesAsync()).Where(g => OfflineRecord.For(g) != null).ToList();
        var game = query.Length == 0 ? null : MatchGame(games, query);
        if (game == null)
        {
            Console.WriteLine("Usage: ./run-cli.sh offline-record <appid|name> [--yes]");
            foreach (var g in games) Console.WriteLine($"  {g.Id}  {g.Name}");
            return 1;
        }

        Console.WriteLine($"Offline Record: {game.Name} opens WITHOUT EasyAntiCheat.");
        Console.WriteLine("  * Using this is at your own risk: your account can be banned.");
        Console.WriteLine("  * Put Steam in offline mode BEFORE you continue.");
        if (OfflineRecord.For(game) is { Tested: false })
        {
            Console.WriteLine("  * THIS GAME IS NOT TESTED. If it connects to the network without EasyAntiCheat, the account can be kicked or banned.");
            Console.WriteLine("  * It may not open without EasyAntiCheat. Nothing stays in its folder if it doesn't.");
            Console.WriteLine("  * AppData, Documents and Saved Games of the Wine prefix are backed up first (at most 2 GiB).");
        }
        else Console.WriteLine("  * Your save is backed up first.");
        Console.WriteLine("  * While a session is pending, don't remove the script from the launch options.");
        Console.WriteLine($"  * Launch options (add before %command%, keep what you already have): {OfflineWrapper.LaunchOption}");
        Console.WriteLine("    Remove any bash -c '...' part that replaces the game's executable.");
        if (!args.Contains("--yes"))
        {
            Console.Write("Type 'yes' to continue: ");
            if (Console.ReadLine()?.Trim() != "yes") return 1;
        }
        var result = OfflineRecord.Start(game, OfflineWrapper.FindCli());
        Console.WriteLine(result.Message);
        return result.Ok ? 0 : 1;
    }

    static void PrintHeader()
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine(@"
╔═══════════════════════════════════════════════════════════════╗
║      Shaderless — Shader Compilation Stutter Killer           ║
║        Kills shader stutter before you play (AMD/NVIDIA)      ║
╚═══════════════════════════════════════════════════════════════╝");
        Console.WriteLine($"  v{Shaderless.Core.AppPaths.Version} — Linux Proton Shader Compiler");
        Console.ResetColor();
    }

    static void PrintUsage()
    {
        Console.WriteLine("Available commands:");
        Console.WriteLine("  ./run-cli.sh status              Show GPU driver and shader cache stats");
        Console.WriteLine("  ./run-cli.sh list                List detected games across Steam, Heroic & Lutris (Native + Flatpak)");
        Console.WriteLine("  ./run-cli.sh diagnose            Inspect all checked library paths, discovered games, and skipped entries");
        Console.WriteLine("  ./run-cli.sh logs                Show data/logs folder path and recent crash.log entries (if any)");
        Console.WriteLine("  ./run-cli.sh settings            Show or update automation & max cache size settings");
        Console.WriteLine("  ./run-cli.sh play <id|name>      Launch a game directly via Steam, Heroic, Lutris, or Proton");
        Console.WriteLine("  ./run-cli.sh record <id|name> [on|off] Enable or disable PSO recorder for a DX12 game");
        Console.WriteLine("  ./run-cli.sh compile <id|name> [--recorded-only] Pre-compile shaders (or only recorded pipelines)");
        Console.WriteLine("  ./run-cli.sh compile-all         Pre-compile shaders for all uncompiled games");
        Console.WriteLine("  ./run-cli.sh cache-compare <id|name> Compare the compiled cache with the game's (Steam + Mesa)");
        Console.WriteLine("  ./run-cli.sh cache-add <id|name>     Add to the game's cache what it doesn't have yet");
        Console.WriteLine("  ./run-cli.sh cache-replace <id|name> [--yes] Swap the game's cache for the compiled one");
        Console.WriteLine("  ./run-cli.sh cache-undo <id|name> [--yes]    Undo the last add or replace");
        Console.WriteLine("  ./run-cli.sh offline-status      Show pending offline (no anti-cheat) sessions");
        Console.WriteLine("  ./run-cli.sh offline-cleanup <appid> Take an offline session's files out of the game folder");
        Console.WriteLine("  ./run-cli.sh offline-record <appid|name> Record in an offline session, without EasyAntiCheat (at your own risk)");
        Console.WriteLine("  ./run-cli.sh offline-recover <appid> [--yes] End a session the cleanup can't (shows first, acts with --yes)");
        Console.WriteLine("  ./run-cli.sh clear <id|name>     Purge shader cache for a specific game (e.g. cyberpunk)");
        Console.WriteLine("  ./run-cli.sh clear-all           Purge ALL GPU driver and game shader caches");
        Console.WriteLine("  ./run-cli.sh clear-cache         Interactive cache clearing menu");
        Console.WriteLine();
    }

    static int HandleSettingsCommand(string[] args)
    {
        var settings = Shaderless.Core.SettingsManager.Load();
        bool modified = false;

        for (int i = 1; i < args.Length; i++)
        {
            if (args[i].Equals("--auto-record", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                bool val = args[++i] is "on" or "true" or "1";
                settings = settings with { AutoRecordAllGames = val };
                modified = true;
            }
            else if (args[i].Equals("--auto-compile", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                bool val = args[++i] is "on" or "true" or "1";
                settings = settings with { AutoCompileOnExit = val };
                modified = true;
            }
            else if (args[i].Equals("--offline-untested", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                bool val = args[++i] is "on" or "true" or "1";
                settings = settings with { OfflineRecordUntested = val };
                modified = true;
            }
            else if ((args[i].Equals("--max-cache-gb", StringComparison.OrdinalIgnoreCase) ||
                      args[i].Equals("--max-cache", StringComparison.OrdinalIgnoreCase)) && i + 1 < args.Length)
            {
                string rawVal = args[++i].TrimEnd('g', 'G', 'b', 'B');
                if (int.TryParse(rawVal, out int gb))
                {
                    settings = settings with { MaxCacheSizeGb = AppSettings.ClampMaxCacheSizeGb(gb) };
                    modified = true;
                }
            }
        }

        if (modified)
        {
            Shaderless.Core.SettingsManager.Save(settings);
            ProtonRunner.RefreshInstalledProtonShaderCacheSettings(settings);
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("Updated settings saved.\n");
            Console.ResetColor();
        }

        Console.WriteLine($"Settings file: {Shaderless.Core.SettingsManager.DefaultSettingsFilePath}");
        Console.WriteLine($"  Auto-Record All Games:          {(settings.AutoRecordAllGames ? "ON" : "OFF")}");
        Console.WriteLine($"  Auto-Compile After Game Closes: {(settings.AutoCompileOnExit ? "ON" : "OFF")}");
        Console.WriteLine($"  Max Shader Cache Size:          {settings.EffectiveMaxCacheSizeGb} GB (5-500 GB)");
        Console.WriteLine($"  Offline Record on untested EasyAntiCheat games: {(settings.OfflineRecordUntested ? "ON" : "OFF")}  (risk of ban)");
        Console.WriteLine("\nUsage: ./run-cli.sh settings [--auto-record on|off] [--auto-compile on|off] [--max-cache-gb <5..500>] [--offline-untested on|off]\n");
        return 0;
    }

    static async Task<int> ShowDriverStatusAsync(IDriverBackend backend)
    {
        Console.WriteLine("Detecting GPU and driver caching configuration...\n");
        var info = await backend.GetDriverInfoAsync();

        Console.WriteLine($"GPU Device:           {info.DeviceName}");
        Console.WriteLine($"Driver Stack:         {info.DriverName} (v{info.DriverVersion})");
        Console.WriteLine($"Vendor:               {info.Vendor}");
        Console.WriteLine($"Global Cache Path:    {info.ShaderCachePath}");
        Console.WriteLine($"Global Cached Files:  {info.CachedFilesCount:N0} entries ({FormatBytes(info.CacheSizeBytes)})");
        if (info.SteamShaderCacheSizeBytes > 0)
        {
            Console.WriteLine($"Steam Shader Caches:  {info.SteamShaderCacheFilesCount:N0} entries ({FormatBytes(info.SteamShaderCacheSizeBytes)})");
        }
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"Total Cache on Disk:  {FormatBytes(info.TotalCacheSizeBytes)}");
        Console.ResetColor();
        Console.WriteLine($"Max Cache Cap:        {Shaderless.Core.SettingsManager.Load().EffectiveMaxCacheSizeGb} GB (configurable via './run-cli.sh settings --max-cache-gb <GB>')");

        Console.WriteLine($"Status:               {info.Status} {(info.StatusMessage != null ? $"({info.StatusMessage})" : "")}");

        string? replayer = FossilizeLocator.FindFossilizeReplay();
        Console.WriteLine($"Pipeline Replayer:    {(replayer != null ? $"Found ({replayer})" : "Not found in system")}");

        Console.WriteLine("\nRecommended Environment Variables:");
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine(backend.GetRecommendedEnvironmentVariables());
        Console.ResetColor();

        return 0;
    }

    static async Task<int> ListGamesAsync(GameManager manager, IDriverBackend backend, string[] filterArgs)
    {
        GameSource? sourceFilter = null;
        bool onlyNeedsCompile = false;
        var searchParts = new List<string>();

        for (int i = 0; i < filterArgs.Length; i++)
        {
            string arg = filterArgs[i];
            if ((arg.Equals("--source", StringComparison.OrdinalIgnoreCase) || arg.Equals("-s", StringComparison.OrdinalIgnoreCase)) && i + 1 < filterArgs.Length)
            {
                string val = filterArgs[++i];
                if (Enum.TryParse<GameSource>(val, ignoreCase: true, out var parsedSource))
                    sourceFilter = parsedSource;
            }
            else if (arg.Equals("--needs-compile", StringComparison.OrdinalIgnoreCase) || arg.Equals("--uncompiled", StringComparison.OrdinalIgnoreCase))
            {
                onlyNeedsCompile = true;
            }
            else if (Enum.TryParse<GameSource>(arg, ignoreCase: true, out var directSource) && searchParts.Count == 0 && !sourceFilter.HasValue)
            {
                sourceFilter = directSource;
            }
            else
            {
                searchParts.Add(arg);
            }
        }

        string? searchQuery = searchParts.Count > 0 ? string.Join(' ', searchParts) : null;

        Console.WriteLine("Scanning game libraries (Steam, Heroic, Lutris — Native & Flatpak)...");
        var allGames = await manager.ScanAllGamesAsync(backend);

        if (allGames.Count == 0)
        {
            Console.WriteLine("No games discovered in Steam, Heroic, or Lutris libraries.");
            Console.WriteLine("Tip: Run './run-cli.sh diagnose' to see all checked paths and why entries were skipped.");
            return 0;
        }

        var games = GameManager.FilterGames(allGames, sourceFilter, searchQuery, onlyNeedsCompile);
        if (games.Count == 0)
        {
            Console.WriteLine($"\n0 of {allGames.Count} installed games matched your filter.");
            Console.WriteLine("Usage: ./run-cli.sh list [--source steam|heroic|lutris] [--needs-compile] [<search>]\n");
            return 0;
        }

        string headerCount = games.Count == allGames.Count
            ? $"Found {games.Count} installed games:"
            : $"Showing {games.Count} of {allGames.Count} installed games:";
        Console.WriteLine($"\n{headerCount}\n");
        Console.WriteLine(string.Format("{0,-15} {1,-28} {2,-14} {3,-22} {4,-10} {5,-10} {6,-12}", "Source", "Name", "Engine", "Status", "Recorded", "Shaders", "Disk Cache"));
        Console.WriteLine(new string('-', 118));

        foreach (var g in games)
        {
            bool isPartialCached = g.State == CacheState.Cached && !string.IsNullOrEmpty(g.CompileNote);
            var color = (g.State == CacheState.Cached && !isPartialCached) ? ConsoleColor.Green : ConsoleColor.Yellow;
            Console.ForegroundColor = color;
            string cacheStr = g.CacheSizeBytes > 0 ? FormatBytes(g.CacheSizeBytes) : "0 B";
            string srcLabel = g.IsFlatpak ? $"{g.Source} (FP)" : g.Source.ToString();
            string statusLabel = g.State == CacheState.Outdated
                ? (!string.IsNullOrEmpty(g.StaleReason) ? $"Stale ({g.StaleReason})" : "Stale")
                : (g.State == CacheState.NeedsCompilation && g.NeedsRecordingFirst)
                    ? "Needs Recording"
                    : isPartialCached
                        ? "Cached (Partial)"
                        : g.State.ToString();
            string recLabel = g.RecordedPsos > 0 ? g.RecordedPsos.ToString("N0") : "-";
            Console.WriteLine(string.Format("{0,-15} {1,-28} {2,-14} {3,-22} {4,-10} {5,-10} {6,-12}",
                srcLabel,
                Truncate(g.Name, 26),
                g.Engine,
                Truncate(statusLabel, 21),
                recLabel,
                $"~{g.TotalShadersEstimated:N0}",
                cacheStr));
            Console.ResetColor();
        }

        Console.WriteLine("\nFilter tip: './run-cli.sh list steam', './run-cli.sh list --needs-compile', or './run-cli.sh list <name>'.");
        Console.WriteLine("Run './run-cli.sh compile <id|name>' to pre-compile shaders ahead of time.\n");
        return 0;
    }

    static async Task<int> ShowDiagnosticsAsync(GameManager manager, IDriverBackend backend)
    {
        Console.WriteLine("Running full library discovery diagnostics (Native, XDG, and Flatpak)...\n");
        var report = await manager.DiagnoseAsync(backend);

        Console.WriteLine($"Driver:         {report.ActiveDriverSummary}");
        Console.WriteLine($"Default Proton: {report.DefaultProtonBinary ?? "Not found"}");
        Console.WriteLine($"Data / Logs:    {report.DataDirectory ?? Shaderless.Core.AppPaths.DataDir}");
        Console.WriteLine($"Crash Log:      {(report.CrashLogExists ? $"{report.CrashLogPath} ({FormatBytes(report.CrashLogSizeBytes)})" : "None (no crashes recorded)")}");
        Console.WriteLine($"XDG_DATA_HOME:  {Shaderless.Core.AppPaths.GetXdgDataHome()}");
        Console.WriteLine($"XDG_CONFIG_HOME:{Shaderless.Core.AppPaths.GetXdgConfigHome()}");
        Console.WriteLine($"XDG_CACHE_HOME: {Shaderless.Core.AppPaths.GetXdgCacheHome()}");

        foreach (var src in report.Sources)
        {
            Console.WriteLine();
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine($"=== {src.Source.ToString().ToUpperInvariant()} ===");
            Console.ResetColor();

            if (!string.IsNullOrEmpty(src.Error))
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"  Source Error: {src.Error}");
                Console.ResetColor();
            }

            Console.WriteLine($"  Checked Paths ({src.CheckedPaths.Count}):");
            foreach (var p in src.CheckedPaths)
            {
                Console.ForegroundColor = p.Exists ? ConsoleColor.Green : ConsoleColor.DarkGray;
                string status = p.Exists ? "[FOUND]  " : "[MISSING]";
                Console.WriteLine($"    {status} {p.Description}: {p.Path}");
                Console.ResetColor();
            }

            Console.WriteLine($"  Discovered Games ({src.DiscoveredGames.Count}):");
            if (src.DiscoveredGames.Count == 0)
            {
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine("    (none)");
                Console.ResetColor();
            }
            else
            {
                foreach (var g in src.DiscoveredGames)
                {
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine($"    + {g.Name} [ID: {g.Id}, Source: {g.SourceLabel}, Engine: {g.Engine}]");
                    Console.ResetColor();
                    Console.WriteLine($"      Install: {g.InstallPath}");
                    Console.WriteLine($"      Exe:     {g.ExecutablePath}");
                    Console.WriteLine($"      Prefix:  {g.PrefixPath ?? "(default/shared)"}");
                    Console.WriteLine($"      Cache:   {FormatBytes(g.CacheSizeBytes)} ({g.State})");
                    string? note = g.State is CacheState.Cached or CacheState.Outdated ? g.CompileNote : g.ReadinessNote;
                    if (!string.IsNullOrEmpty(note))
                    {
                        Console.ForegroundColor = ConsoleColor.Yellow;
                        Console.WriteLine($"      Note:    ⚠ {note}");
                        Console.ResetColor();
                    }
                }
            }

            Console.WriteLine($"  Skipped Entries ({src.SkippedItems.Count}):");
            if (src.SkippedItems.Count == 0)
            {
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine("    (none)");
                Console.ResetColor();
            }
            else
            {
                foreach (var s in src.SkippedItems)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    string fpTag = s.IsFlatpak ? " [Flatpak]" : "";
                    Console.WriteLine($"    - {s.NameOrId}{fpTag}: {s.Reason}");
                    Console.ForegroundColor = ConsoleColor.DarkGray;
                    Console.WriteLine($"      Path: {s.Path}");
                    Console.ResetColor();
                }
            }
        }

        Console.WriteLine();
        return 0;
    }

    static GameInfo? MatchGame(IReadOnlyList<GameInfo> games, string targetQuery) =>
        games.FirstOrDefault(g => g.Id.Equals(targetQuery, StringComparison.OrdinalIgnoreCase)) ??
        games.FirstOrDefault(g => g.RawId.Equals(targetQuery, StringComparison.OrdinalIgnoreCase)) ??
        games.FirstOrDefault(g => g.Name.Contains(targetQuery, StringComparison.OrdinalIgnoreCase));

    static async Task<int> PlayGameAsync(GameManager manager, IDriverBackend backend, string targetQuery)
    {
        var games = await manager.ScanAllGamesAsync(backend);
        var game = MatchGame(games, targetQuery);

        if (game == null)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Game matching '{targetQuery}' was not found in installed libraries.");
            Console.ResetColor();
            return 1;
        }

        var result = GameLauncher.Launch(game);
        if (!result.Ok)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"ERROR: {result.Message}");
            Console.ResetColor();
            return 1;
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"▶ {result.Message}");
        Console.ResetColor();
        return 0;
    }

    static async Task<int> RecordGameAsync(GameManager manager, IDriverBackend backend, string[] recArgs)
    {
        bool? targetState = null;
        string targetQuery;
        if (recArgs.Length >= 2 && (recArgs[^1].Equals("on", StringComparison.OrdinalIgnoreCase) || recArgs[^1].Equals("off", StringComparison.OrdinalIgnoreCase)))
        {
            targetState = recArgs[^1].Equals("on", StringComparison.OrdinalIgnoreCase);
            targetQuery = string.Join(' ', recArgs.Take(recArgs.Length - 1));
        }
        else
        {
            targetQuery = string.Join(' ', recArgs);
        }

        var games = await manager.ScanAllGamesAsync(backend);
        var game = MatchGame(games, targetQuery);
        if (game == null)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Game matching '{targetQuery}' was not found in installed libraries.");
            Console.ResetColor();
            return 1;
        }

        bool enable = targetState ?? !RecorderManager.IsInstalled(game);
        try
        {
            if (enable)
            {
                RecorderManager.Install(game);
                Shaderless.Core.SettingsManager.SetGameAutoRecordOptOut(game.Id, optOut: false);
                bool hasCompanion = RecorderManager.NeedsStreamlineCompanion(game);
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"● Recorder enabled for '{game.Name}' ({(hasCompanion ? "d3d12.dll + Streamline companion dxgi.dll installed" : "d3d12.dll installed")}).");
                Console.ResetColor();
            }
            else
            {
                RecorderManager.Uninstall(game);
                Shaderless.Core.SettingsManager.SetGameAutoRecordOptOut(game.Id, optOut: true);
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"○ Recorder disabled for '{game.Name}'.");
                Console.ResetColor();
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"ERROR: {ex.Message}");
            Console.ResetColor();
            return 1;
        }
    }

    static async Task<int> CacheCommandAsync(GameManager manager, IDriverBackend backend, string command, string[] args)
    {
        bool yes = false;
        string? from = null;
        var query = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--yes") yes = true;
            else if (args[i] == "--from" && i + 1 < args.Length && command is "cache-compare" or "cache-add") from = Path.GetFullPath(args[++i]);
            else query.Add(args[i]);
        }
        if (query.Count == 0 || query.Any(q => q.StartsWith("--", StringComparison.Ordinal)))
        {
            Console.WriteLine("Usage: ./run-cli.sh cache-compare|cache-add <appid|name> [--from <folder>] [--yes]");
            Console.WriteLine("       ./run-cli.sh cache-replace|cache-undo <appid|name> [--yes]");
            return 1;
        }
        var game = MatchGame(await manager.ScanAllGamesAsync(backend), string.Join(' ', query));
        if (game == null)
        {
            Console.WriteLine($"Game matching '{string.Join(' ', query)}' was not found in installed libraries.");
            return 1;
        }
        if (!CompiledCache.Applies(game, backend))
        {
            Console.WriteLine($"'{game.Name}' has no separately compiled cache: only native Steam games on Mesa or the NVIDIA driver do.");
            return 1;
        }

        var options = new CacheApplyOptions { Yes = yes, From = from };
        if (command == "cache-compare")
        {
            if (from != null && CompiledCache.SourceProblem(game, from) is { } problem)
            {
                Console.WriteLine(problem);
                return 1;
            }
            string source = from ?? CompiledCache.PathFor(game.RawId), cache = CompiledCache.GameCachePath(game);
            var c = CompiledCache.Compare(source, cache);
            Console.WriteLine($"Compiled:     {source}");
            Console.WriteLine($"Game's cache: {cache}");
            if (c.Problem != null)
            {
                Console.WriteLine($"Can't compare: {c.Problem}");
                return 1;
            }
            Console.WriteLine($"{c.New:N0} new, {c.Common:N0} already in the game's cache, {c.OnlyGame:N0} only in the game's");
            return 0;
        }

        var result = command switch
        {
            "cache-add" => CompiledCache.Add(game, options),
            "cache-replace" => CompiledCache.Replace(game, options),
            _ => CompiledCache.Undo(game, options)
        };
        Console.WriteLine(result.Message);
        if (result.Status == CacheApplyStatus.NeedsConfirmation) Console.WriteLine("Run again with --yes to go ahead.");
        return result.Ok ? 0 : 1;
    }

    static async Task<int> CompileGameAsync(GameManager manager, IDriverBackend backend, string targetQuery, bool recordedOnly = false, bool yes = false)
    {
        var games = await manager.ScanAllGamesAsync(backend);
        var game = MatchGame(games, targetQuery);

        if (game == null)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Game matching '{targetQuery}' was not found in installed libraries.");
            Console.ResetColor();
            return 1;
        }

        Console.WriteLine($"Preparing pre-compilation for: {game.Name} ({game.SourceLabel}, ID: {game.Id}){(recordedOnly ? " [Recorded Only]" : "")}");
        Console.WriteLine($"Engine: {game.Engine} | Estimated Shaders: {game.TotalShadersEstimated:N0} | Recorded PSOs: {game.RecordedPsos:N0}");
        Console.WriteLine($"Game Directory: {game.InstallPath}\n");

        // Ctrl+C, SIGTERM and a closed terminal stop the compiler too
        using var stop = new CancellationTokenSource();
        var signals = new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP }
            .Select(signal => PosixSignalRegistration.Create(signal, context =>
            {
                context.Cancel = true;
                stop.Cancel();
            }))
            .ToList();

        var coordinator = new ShaderCompilerCoordinator(manager, backend)
        {
            ConfirmLargeCompile = async (request, token) =>
            {
                Console.WriteLine($"\n\nRe-compiling '{request.GameName}' means {request.Count:N0} pipelines" +
                    (request.Estimate != null ? $", {request.Estimate} at the last measured speed." : " (no measured speed yet)."));
                if (yes) return true;
                if (Console.IsInputRedirected)
                {
                    Console.WriteLine("Run again with --yes to go ahead.");
                    return false;
                }
                Console.Write("Go ahead? (y/N): ");
                string? answer = await Task.Run(Console.ReadLine, token).WaitAsync(token);
                return answer?.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) == true;
            }
        };
        CompilationProgress? lastProgress = null;

        try
        {
            await foreach (var progress in coordinator.CompileGameShadersAsync(game, stop.Token, recordedOnly))
            {
                lastProgress = progress;
                RenderProgressBar(progress.Percentage, progress.ProcessedShaders, progress.TotalShaders, progress.CurrentAction);
            }
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("\n\nStopped. What was compiled is kept; the next compile continues from there.\n");
            return 130;
        }
        finally { signals.ForEach(s => s.Dispose()); }

        if (lastProgress?.Stopped == true)
        {
            Console.WriteLine($"\n\n{lastProgress.CurrentAction}\n");
            return 1;
        }

        if (lastProgress?.Failed == true)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"\n\nERROR: {lastProgress.ErrorMessage ?? lastProgress.CurrentAction}\n");
            Console.ResetColor();
            return 1;
        }

        if (lastProgress != null && !lastProgress.CacheVerified)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"\n\nWARNING: {lastProgress.CurrentAction}\n");
            Console.ResetColor();
            return 0;
        }

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\n\n{lastProgress?.CurrentAction ?? $"Cache ready for '{game.Name}'."}");
        Console.WriteLine(lastProgress?.NotApplied == true
            ? $"Compiled, not applied. To give it to the game: ./run-cli.sh cache-add {game.Id}\n"
            : "Shader cache is installed and ready.\n");
        Console.ResetColor();

        return 0;
    }

    static async Task<int> CompileAllGamesAsync(GameManager manager, IDriverBackend backend, CancellationToken cancellationToken = default)
    {
        var games = await manager.ScanAllGamesAsync(backend, cancellationToken);
        var needsRec = games.Where(g => g.State == CacheState.NeedsCompilation && g.NeedsRecordingFirst).ToList();
        var uncompiled = games
            .Where(g => (g.State != CacheState.Cached || g.NewRecordedPsos > 0) && !g.NeedsRecordingFirst)
            .ToList();

        if (needsRec.Count > 0)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"Skipping {needsRec.Count} game(s) that require ● Record + ~5 min gameplay first: {string.Join(", ", needsRec.Select(g => g.Name))}\n");
            Console.ResetColor();
        }

        if (uncompiled.Count == 0)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("All compilable games are already cached and up to date!");
            Console.ResetColor();
            return 0;
        }

        Console.WriteLine($"Starting batch compilation for {uncompiled.Count} games...\n");
        foreach (var game in uncompiled)
        {
            if (await CompileGameAsync(manager, backend, game.Id) == 130) return 130;
        }

        return 0;
    }

    static async Task<int> ClearGameCacheAsync(GameManager manager, IDriverBackend backend, string targetQuery)
    {
        var games = await manager.ScanAllGamesAsync(backend);
        var game = MatchGame(games, targetQuery);

        if (game == null)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Game matching '{targetQuery}' was not found in installed libraries.");
            Console.ResetColor();
            return 1;
        }

        var (bytes, files, cachePath) = await backend.GetGameCacheStatsAsync(game.Id, game.Source, game.PrefixPath);
        if (CompiledCache.Applies(game, backend))
        {
            (bytes, files) = CompiledCache.Stats(game.RawId);
            cachePath = CompiledCache.PathFor(game.RawId);
            Console.WriteLine("Only what Shaderless compiled is cleared: the game's Steam cache and the backups stay.");
        }
        Console.WriteLine($"Target game:         {game.Name} ({game.SourceLabel}, ID: {game.Id})");
        Console.WriteLine($"Cache location:      {(string.IsNullOrEmpty(cachePath) ? "N/A" : cachePath)}");
        Console.WriteLine($"Current cache size:  {FormatBytes(bytes)} ({files:N0} files)");

        if (bytes == 0)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("Shader cache is already 0 B (empty). Nothing to clean.");
            Console.ResetColor();
            return 0;
        }

        Console.Write($"\nAre you sure you want to delete shader cache for '{game.Name}'? (y/N): ");
        string? confirm = Console.ReadLine();
        if (confirm?.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) != true)
        {
            Console.WriteLine("Operation cancelled.");
            return 0;
        }

        Console.WriteLine("Deleting shader cache...");
        await backend.ClearGameCacheAsync(game.Id, game.Source, game.PrefixPath);

        // Verify on disk
        long afterBytes = CompiledCache.Applies(game, backend)
            ? CompiledCache.Stats(game.RawId).Bytes
            : (await backend.GetGameCacheStatsAsync(game.Id, game.Source, game.PrefixPath)).Bytes;
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\nSUCCESS: Shader cache for '{game.Name}' has been purged from disk!");
        Console.WriteLine($"Space freed: {FormatBytes(bytes)}");
        Console.WriteLine($"New state:   NeedsCompilation ({FormatBytes(afterBytes)})");
        Console.ResetColor();
        return 0;
    }

    static async Task<int> ClearAllCachesAsync(IDriverBackend backend)
    {
        var info = await backend.GetDriverInfoAsync();
        Console.WriteLine($"Total cache detected on disk: {FormatBytes(info.TotalCacheSizeBytes)}");
        Console.WriteLine($"  - Global Driver Cache:      {FormatBytes(info.CacheSizeBytes)} ({info.ShaderCachePath})");
        if (info.SteamShaderCacheSizeBytes > 0)
        {
            Console.WriteLine($"  - Steam Game Shader Caches: {FormatBytes(info.SteamShaderCacheSizeBytes)}");
        }

        if (backend is MesaBackend or NvidiaBackend)
            Console.WriteLine("Native Steam games keep their Steam cache: only what Shaderless compiled for them is deleted.");
        Console.Write("\nAre you sure you want to purge ALL GPU driver and Steam game shader caches? (y/N): ");
        string? confirm = Console.ReadLine();
        if (confirm?.Trim().Equals("y", StringComparison.OrdinalIgnoreCase) != true)
        {
            Console.WriteLine("Operation cancelled.");
            return 0;
        }

        Console.WriteLine("Purging all driver and game shader caches from disk...");
        await backend.ClearAllCachesAsync();

        var afterInfo = await backend.GetDriverInfoAsync();
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\nSUCCESS: All shader caches successfully purged from disk!");
        Console.WriteLine($"Remaining cache size: {FormatBytes(afterInfo.TotalCacheSizeBytes)}");
        Console.ResetColor();
        return 0;
    }

    static async Task<int> ClearCacheInteractiveAsync(GameManager manager, IDriverBackend backend)
    {
        Console.WriteLine("Select cache purge option:");
        Console.WriteLine("  1) Clear ALL GPU driver and Steam game shader caches");
        Console.WriteLine("  2) Clear shader cache for a specific game");
        Console.WriteLine("  3) Clear only global driver cache");
        Console.WriteLine("  q) Cancel");
        Console.Write("\nEnter choice (1-3, q): ");
        string? choice = Console.ReadLine()?.Trim();

        switch (choice)
        {
            case "1":
                return await ClearAllCachesAsync(backend);
            case "2":
                Console.Write("Enter game name or App ID: ");
                string? query = Console.ReadLine()?.Trim();
                if (string.IsNullOrEmpty(query))
                {
                    Console.WriteLine("No game specified. Cancelled.");
                    return 0;
                }
                return await ClearGameCacheAsync(manager, backend, query);
            case "3":
                Console.WriteLine("Purging global driver cache...");
                await backend.ClearCacheAsync();
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine("Global driver cache cleared.");
                Console.ResetColor();
                return 0;
            default:
                Console.WriteLine("Cancelled.");
                return 0;
        }
    }

    static void RenderProgressBar(double percentage, int current, int total, string action)
    {
        int barWidth = 30;
        int filled = (int)Math.Round((percentage / 100.0) * barWidth);
        string bar = new string('█', Math.Min(barWidth, filled)) + new string('░', Math.Max(0, barWidth - filled));

        Console.Write($"\r[{bar}] {percentage,5:F1}% ({current}/{total}) — {Truncate(action, 45)}");
    }

    static string FormatBytes(long bytes)
    {
        string[] suffixes = { "B", "KB", "MB", "GB", "TB" };
        int i = 0;
        double d = bytes;
        while (d >= 1024 && i < suffixes.Length - 1)
        {
            d /= 1024;
            i++;
        }
        return $"{d:0.##} {suffixes[i]}";
    }

    static int ShowCrashLog()
    {
        var status = Shaderless.Core.CrashLogger.GetStatus();
        Console.WriteLine($"Data / Logs Directory: {status.DataDir}");
        Console.WriteLine($"Crash Log File:        {status.CrashLogPath}");
        if (!status.Exists)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("\nNo crashes recorded (crash.log does not exist).");
            Console.ResetColor();
            return 0;
        }

        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"Size: {FormatBytes(status.SizeBytes)} • Last modified: {status.LastModifiedUtc:u}\n");
        Console.ResetColor();

        string? tail = Shaderless.Core.CrashLogger.ReadRecentTail();
        if (!string.IsNullOrEmpty(tail))
        {
            Console.WriteLine(tail);
        }
        return 0;
    }

    static string Truncate(string val, int maxLen)
    {
        if (string.IsNullOrEmpty(val)) return string.Empty;
        return val.Length <= maxLen ? val : val.Substring(0, maxLen - 3) + "...";
    }
}
