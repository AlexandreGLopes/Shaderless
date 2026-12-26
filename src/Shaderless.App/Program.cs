using Photino.NET;
using Shaderless.Core.Drivers;
using Shaderless.Core.Games;
using Shaderless.Core.Models;
using Shaderless.Core.Pipelines;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Shaderless.App;

class Program
{
    [System.Runtime.InteropServices.DllImport("libc.so.6", SetLastError = true)]
    private static extern int setenv(string name, string value, int overwrite);

    private static void SetNativeEnv(string name, string value)
    {
        Environment.SetEnvironmentVariable(name, value);
        try { setenv(name, value, 1); } catch { }
    }

    private static void TrySetNativeClipboard(string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        var candidates = new List<(string Exe, string[] Args)>();
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            candidates.Add(("wl-copy", Array.Empty<string>()));
        }
        candidates.Add(("xclip", new[] { "-selection", "clipboard" }));
        candidates.Add(("xsel", new[] { "--clipboard", "--input" }));

        foreach (var (exe, args) in candidates)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(exe)
                {
                    RedirectStandardInput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                foreach (var a in args) psi.ArgumentList.Add(a);

                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc == null) continue;
                proc.StandardInput.Write(text);
                proc.StandardInput.Close();
                proc.WaitForExit(250);
                return;
            }
            catch
            {
                // Try next clipboard utility
            }
        }
    }

    [STAThread]
    static void Main(string[] args)
    {
        Shaderless.Core.CrashLogger.RegisterGlobalHandlers("Shaderless.App");
        try
        {
            RunApp(args);
        }
        catch (Exception ex)
        {
            Shaderless.Core.CrashLogger.LogException(ex, "Shaderless.App Main Fatal");
            throw;
        }
    }

    private static void RunApp(string[] args)
    {
        // Fix GTK3 / WebKitGTK Wayland & DMA-BUF rendering issues on both NVIDIA and AMD (RADV)
        var (backend, backendReason) = WindowBackend.Choose(
            Environment.GetEnvironmentVariable("SHADERLESS_WINDOW_BACKEND"),
            Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"),
            Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"),
            WindowBackend.HasNvidia());
        // for this window only: Steam and games started from here keep the user's own value
        WindowBackend.SetNativeOnly("GDK_BACKEND", backend);
        Console.WriteLine($"Window backend: {backend} ({backendReason})");
        SetNativeEnv("WEBKIT_DISABLE_DMABUF_RENDERER", "1");
        SetNativeEnv("WEBKIT_DISABLE_COMPOSITING_MODE", "1");

        // before anything below can start a process
        ChildExitSignal.Capture();

        // Keep installed Proton user_settings.py files up to date in the background on startup
        _ = Task.Run(() =>
        {
            try { ProtonRunner.RefreshInstalledProtonShaderCacheSettings(); } catch { }
        });

        IDriverBackend? driverBackend = null;
        GameManager gameManager = new GameManager();

        // Pre-warm library discovery & cache state immediately in parallel while GTK / WebKitGTK initializes the window
        Task<(IDriverBackend Backend, DriverInfo Driver, IReadOnlyList<GameInfo> Games)>? startupPrewarmTask = Task.Run(async () =>
        {
            OfflineWrapper.TryInstall();
            OfflineCleanup.TryCleanAll();
            CompileWork.CleanLeftovers();
            var backend = await DriverDetector.DetectActiveBackendAsync();
            var drv = await backend.GetDriverInfoAsync();
            var gms = await gameManager.ScanAllGamesAsync(backend, preloadedDriverInfo: drv);
            return (backend, drv, gms);
        });

        var window = new PhotinoWindow()
            .SetLogVerbosity(0)   // otherwise every message sent to the page is printed
            .SetTitle($"Shaderless v{Shaderless.Core.AppPaths.Version} — Linux Proton Shader Compiler")
            .SetUseOsDefaultSize(false)
            .SetMinSize(900, 600)
            .SetSize(1150, 750)
            .Center()
            .SetResizable(true);

        window.RegisterWindowCreatedHandler((_, _) => ChildExitSignal.Restore());

        string iconPath = Path.Combine(AppContext.BaseDirectory, "shaderless.png");
        if (File.Exists(iconPath)) window.SetIconFile(iconPath);

        bool clientAcknowledged = false;
        var stateLock = new SemaphoreSlim(1, 1);
        var stateCoalesceGate = new object();
        Task? inFlightStateTask = null;
        var compileLock = new SemaphoreSlim(1, 1);
        var sendLock = new object();
        IReadOnlyList<GameInfo> lastKnownGames = Array.Empty<GameInfo>();

        // offline sessions: an expired request is removed when read, so its notice is kept here until dismissed
        var offlineGate = new object();
        var expiredNotices = new Dictionary<string, OfflineSessionInfo>();
        IReadOnlyList<OfflineSessionInfo> offlineSessions = [];
        IReadOnlyList<OfflineSessionInfo> ReadOfflineSessions()
        {
            lock (offlineGate)
            {
                var current = OfflineStatus.Read(OfflineWrapper.FindCli());
                foreach (var session in current)
                    if (session.Kind == "expired") expiredNotices[session.AppId] = session;
                    else expiredNotices.Remove(session.AppId);
                return offlineSessions = [.. current.Where(s => s.Kind != "expired"), .. expiredNotices.Values];
            }
        }

        // closing the window, SIGTERM and Ctrl+C stop the compile and everything it started
        using var shutdown = new CancellationTokenSource();

        void SafeSendWebMessage(string json)
        {
            lock (sendLock)
            {
                if (!shutdown.IsCancellationRequested) window.SendWebMessage(json);
            }
        }

        void SendJson(object message) => SafeSendWebMessage(JsonSerializer.Serialize(
            message, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

        CancellationTokenSource? activeCompileStop = null;
        TaskCompletionSource<bool>? compileConfirmation = null;
        int stopRequests = 0;   // a Stop also ends the rest of a compile-all

        async Task RunStateDispatchCoreAsync()
        {
            await stateLock.WaitAsync();
            try
            {
                DriverInfo driver;
                IReadOnlyList<GameInfo> games;
                var prewarm = Interlocked.Exchange(ref startupPrewarmTask, null);
                if (prewarm != null)
                {
                    var prewarmed = await prewarm;
                    driverBackend ??= prewarmed.Backend;
                    driver = prewarmed.Driver;
                    games = prewarmed.Games;
                }
                else
                {
                    if (driverBackend == null)
                    {
                        driverBackend = await DriverDetector.DetectActiveBackendAsync();
                    }

                    driver = await driverBackend.GetDriverInfoAsync();
                    games = await gameManager.ScanAllGamesAsync(driverBackend, preloadedDriverInfo: driver);
                }

                lastKnownGames = games;
                Shaderless.Core.CrashLogger.SetActiveDriverSummary(
                    $"{driver.DeviceName} • {driver.DriverName} (v{driver.DriverVersion})");
                var settings = Shaderless.Core.SettingsManager.Load();
                var crashLog = Shaderless.Core.CrashLogger.GetStatus();
                var offline = new
                {
                    launchOption = OfflineWrapper.LaunchOption,
                    sessions = ReadOfflineSessions()
                };

                // offlineRecord per game: "tested", "untested" or null (5.10). Only games with EasyAntiCheat are looked at.
                var camel = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
                var gamesNode = JsonSerializer.SerializeToNode(games, camel)!.AsArray();
                for (int i = 0; i < games.Count; i++)
                    gamesNode[i]!["offlineRecord"] = games[i].AntiCheat == "EasyAntiCheat"
                        ? OfflineEacResolver.Kind(games[i], settings) : null;

                var payload = JsonSerializer.Serialize(new
                {
                    type = "state",
                    driver,
                    games = gamesNode,
                    settings,
                    crashLog,
                    offline
                }, camel);

                SafeSendWebMessage(payload);
            }
            catch (Exception ex)
            {
                Shaderless.Core.CrashLogger.LogException(ex, "Shaderless.App StateDispatch");
                Console.Error.WriteLine($"Error preparing state dispatch: {ex.Message}");
            }
            finally
            {
                stateLock.Release();
            }
        }

        async Task SendCurrentStateAsync(bool waitIfBusy = false)
        {
            if (waitIfBusy)
            {
                await RunStateDispatchCoreAsync();
                return;
            }

            Task taskToAwait;
            lock (stateCoalesceGate)
            {
                if (inFlightStateTask == null || inFlightStateTask.IsCompleted)
                {
                    inFlightStateTask = RunStateDispatchCoreAsync();
                }
                taskToAwait = inFlightStateTask;
            }
            await taskToAwait;
        }

        string? activeCompilingGameId = null;

        async Task RunGameCompilationAsync(GameInfo game, CancellationToken ct = default, bool recordedOnly = false, bool automatic = false)
        {
            if (!await compileLock.WaitAsync(0, ct))
                return;

            activeCompilingGameId = game.Id;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdown.Token);
            activeCompileStop = stop;
            try
            {
                if (driverBackend == null)
                    driverBackend = await DriverDetector.DetectActiveBackendAsync(stop.Token);

                var coordinator = new ShaderCompilerCoordinator(gameManager, driverBackend)
                {
                    // nobody may be looking when a compile starts by itself: a very large one is declined
                    ConfirmLargeCompile = automatic ? null : async (request, token) =>
                    {
                        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        compileConfirmation = answer;
                        SendJson(new { type = "confirm-compile", request.GameId, request.GameName, request.Count, request.Estimate });
                        return await answer.Task.WaitAsync(token);
                    }
                };
                await foreach (var progress in coordinator.CompileGameShadersAsync(game, stop.Token, recordedOnly))
                {
                    var pObj = new
                    {
                        type = "progress",
                        gameId = progress.GameId,
                        gameName = progress.GameName,
                        processedShaders = progress.ProcessedShaders,
                        totalShaders = progress.TotalShaders,
                        percentage = progress.Percentage,
                        currentAction = progress.CurrentAction,
                        isComplete = progress.IsComplete,
                        failed = progress.Failed,
                        errorMessage = progress.ErrorMessage,
                        failedShaders = progress.FailedShaders,
                        cacheVerified = progress.CacheVerified,
                        notApplied = progress.NotApplied,
                        stopped = progress.Stopped
                    };
                    var pJson = JsonSerializer.Serialize(pObj, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                    SafeSendWebMessage(pJson);
                }

                await SendCurrentStateAsync(waitIfBusy: true);
            }
            catch (OperationCanceledException)
            {
                SendJson(new
                {
                    type = "progress", gameId = game.Id, gameName = game.Name, processedShaders = 0, totalShaders = 0, percentage = 0,
                    currentAction = "Stopped. What was compiled is kept; the next compile continues from there.",
                    isComplete = true, failed = false, stopped = true
                });
                if (!shutdown.IsCancellationRequested) await SendCurrentStateAsync(waitIfBusy: true);
            }
            catch (Exception ex)
            {
                Shaderless.Core.CrashLogger.LogException(ex, $"CompileGame ({game.Name} [{game.Id}])");
                SafeSendWebMessage(JsonSerializer.Serialize(new
                {
                    type = "progress",
                    gameId = game.Id,
                    gameName = game.Name,
                    processedShaders = 0,
                    totalShaders = 0,
                    percentage = 0,
                    currentAction = $"Unexpected error during compile: {ex.Message} (logged to crash.log)",
                    isComplete = true,
                    failed = true,
                    errorMessage = ex.Message
                }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            }
            finally
            {
                activeCompilingGameId = null;
                activeCompileStop = null;
                compileLock.Release();
            }
        }

        using var exitMonitor = new GameExitMonitor(
            () => lastKnownGames,
            async (exitedGame, ct) =>
            {
                GameInfo target = exitedGame;
                try
                {
                    // Rescan (the exit monitor already imported the finished session) and push it to the window before the
                    // compile starts, so the card shows the new "Recorded Pipelines" count instead of the pre-launch one.
                    if (clientAcknowledged)
                        await SendCurrentStateAsync(waitIfBusy: true);
                    else if (driverBackend != null)
                        lastKnownGames = await gameManager.ScanAllGamesAsync(driverBackend);
                    target = lastKnownGames.FirstOrDefault(g => g.Id == exitedGame.Id) ?? exitedGame;
                }
                catch { }
                // the session's cleanup hasn't run yet: nothing to compile from
                if (OfflineSessionGuard.LaunchBlockReason(target) != null) return;
                await RunGameCompilationAsync(target, ct, recordedOnly: gameManager.IsSavedAsRecordedOnly(target.Id), automatic: true);
            },
            onGameExited: async (_, _) =>
            {
                if (clientAcknowledged && compileLock.CurrentCount > 0)
                {
                    await SendCurrentStateAsync(waitIfBusy: true);
                }
            },
            onGamesStarted: (startedGames, _) =>
            {
                var startedIds = new HashSet<string>(startedGames.Select(g => g.Id), StringComparer.Ordinal);
                lastKnownGames = lastKnownGames
                    .Select(g => startedIds.Contains(g.Id) ? g with { IsRunning = true } : g)
                    .ToList();

                if (clientAcknowledged)
                {
                    var msgJson = JsonSerializer.Serialize(new
                    {
                        type = "running-changed",
                        gameIds = startedIds.ToArray(),
                        isRunning = true
                    }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                    SafeSendWebMessage(msgJson);
                }
                return Task.CompletedTask;
            });
        exitMonitor.Start();

        using var configWatchCts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            string? lastProtonSig = null;
            int ticks = 0;
            try { lastProtonSig = ProtonRunner.GetLauncherProtonConfigSignature(); } catch { }

            while (!configWatchCts.Token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(2000, configWatchCts.Token);
                    if (!clientAcknowledged)
                        continue;

                    // the wrapper ends a session after the game has closed: follow it while one is shown (compiling too)
                    var shown = offlineSessions.Where(s => s.Kind != "expired").ToList();
                    if (shown.Count > 0 && ++ticks % 3 == 0 &&
                        !ReadOfflineSessions().Where(s => s.Kind != "expired").SequenceEqual(shown))
                    {
                        // the banner first: a rescan can take longer
                        SendJson(new { type = "offline", sessions = offlineSessions });
                        if (compileLock.CurrentCount != 0) await SendCurrentStateAsync(waitIfBusy: true);
                    }
                    if (compileLock.CurrentCount == 0)
                        continue;

                    string currentSig = ProtonRunner.GetLauncherProtonConfigSignature();
                    if (lastProtonSig == null)
                    {
                        lastProtonSig = currentSig;
                        continue;
                    }

                    if (!string.Equals(lastProtonSig, currentSig, StringComparison.Ordinal))
                    {
                        lastProtonSig = currentSig;
                        await SendCurrentStateAsync(waitIfBusy: true);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch { }
            }
        });

        int updateCheckStarted = 0;

        window.RegisterWebMessageReceivedHandler((sender, message) =>
        {
            Task.Run(async () =>
            {
                try
                {
                    using var doc = JsonDocument.Parse(message);
                    string? action = doc.RootElement.GetProperty("action").GetString();

                    if (action == "ack")
                    {
                        clientAcknowledged = true;
                        if (Interlocked.Exchange(ref updateCheckStarted, 1) == 0)
                        {
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    string? dismissed = Shaderless.Core.SettingsManager.Load().DismissedUpdateTag;
                                    var update = await Shaderless.Core.UpdateChecker.CheckForUpdateAsync(dismissedTag: dismissed);
                                    if (update != null)
                                    {
                                        var updJson = JsonSerializer.Serialize(new
                                        {
                                            type = "update-available",
                                            update
                                        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                                        SafeSendWebMessage(updJson);
                                    }
                                }
                                catch { }
                            });
                        }
                        return;
                    }

                    if (action == "stop")
                    {
                        string? stopId = doc.RootElement.GetProperty("gameId").GetString();
                        if (stopId == activeCompilingGameId)
                        {
                            Interlocked.Increment(ref stopRequests);
                            try { activeCompileStop?.Cancel(); }
                            catch (ObjectDisposedException) { }
                        }
                        return;
                    }

                    if (action == "confirm-compile")
                    {
                        compileConfirmation?.TrySetResult(
                            doc.RootElement.TryGetProperty("accepted", out var ok) && ok.ValueKind == JsonValueKind.True);
                        return;
                    }

                    if (action == "dismiss-welcome")
                    {
                        Shaderless.Core.SettingsManager.MarkWelcomeSeen();
                        return;
                    }

                    if (action == "dismiss-update")
                    {
                        string? tag = doc.RootElement.TryGetProperty("tag", out var tagProp) ? tagProp.GetString() : null;
                        Shaderless.Core.SettingsManager.SetDismissedUpdateTag(tag);
                        return;
                    }

                    if (action == "open-data-dir")
                    {
                        try
                        {
                            string dataDir = Shaderless.Core.AppPaths.DataDir;
                            Directory.CreateDirectory(dataDir);
                            var psi = new System.Diagnostics.ProcessStartInfo("xdg-open")
                            {
                                UseShellExecute = false,
                                CreateNoWindow = true
                            };
                            psi.ArgumentList.Add(dataDir);
                            System.Diagnostics.Process.Start(psi);
                        }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine($"Failed to open data directory: {ex.Message}");
                        }
                        return;
                    }

                    if (action == "copy-crash-log")
                    {
                        string? tail = Shaderless.Core.CrashLogger.ReadRecentTail();
                        bool hasLog = !string.IsNullOrEmpty(tail);
                        if (hasLog)
                        {
                            TrySetNativeClipboard(tail!);
                        }
                        SafeSendWebMessage(JsonSerializer.Serialize(new
                        {
                            type = "crash-log-copied",
                            hasLog,
                            text = tail ?? string.Empty,
                            path = Shaderless.Core.CrashLogger.CrashLogPath
                        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
                        return;
                    }

                    if (action == "copy-text")
                    {
                        if (doc.RootElement.TryGetProperty("text", out var txtProp))
                        {
                            string? text = txtProp.GetString();
                            if (!string.IsNullOrEmpty(text) && text.Length <= 512)
                            {
                                TrySetNativeClipboard(text);
                            }
                        }
                        return;
                    }

                    if (action == "open-url")
                    {
                        if (doc.RootElement.TryGetProperty("url", out var urlProp))
                        {
                            string? url = urlProp.GetString();
                            if (!string.IsNullOrWhiteSpace(url) &&
                                Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                                uri.Scheme == Uri.UriSchemeHttps)
                            {
                                try
                                {
                                    var psi = new System.Diagnostics.ProcessStartInfo("xdg-open")
                                    {
                                        UseShellExecute = false,
                                        CreateNoWindow = true
                                    };
                                    psi.ArgumentList.Add(uri.AbsoluteUri);
                                    System.Diagnostics.Process.Start(psi);
                                }
                                catch (Exception ex)
                                {
                                    Console.Error.WriteLine($"Failed to open external URL: {ex.Message}");
                                }
                            }
                        }
                        return;
                    }

                    if (driverBackend == null)
                    {
                        driverBackend = await DriverDetector.DetectActiveBackendAsync();
                    }

                    if (action == "dismiss-offline-notice")
                    {
                        string appId = doc.RootElement.GetProperty("appId").GetString()!;
                        lock (offlineGate) expiredNotices.Remove(appId);
                        await SendCurrentStateAsync(waitIfBusy: true);
                    }
                    else if (action == "offline-preview")
                    {
                        // the size of the save backup an untested game would get, for the confirmation dialog
                        string gameId = doc.RootElement.GetProperty("gameId").GetString()!;
                        var game = lastKnownGames.FirstOrDefault(g => g.Id == gameId);
                        string? sizeText = null;
                        if (game != null && OfflineRecord.For(game) is { Tested: false })
                        {
                            try
                            {
                                sizeText = OfflineSaves.Describe(OfflineSaves.Measure(
                                    OfflineSaves.UserDir(game.Id, game.InstallPath, game.PrefixPath)));
                            }
                            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { sizeText = $"unknown ({e.Message})"; }
                        }
                        SafeSendWebMessage(JsonSerializer.Serialize(
                            new { type = "offline-preview", gameId, backup = sizeText },
                            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
                    }
                    else if (action == "offline-record")
                    {
                        string gameId = doc.RootElement.GetProperty("gameId").GetString()!;
                        var game = lastKnownGames.FirstOrDefault(g => g.Id == gameId);
                        // only the confirmation dialog sends this, once per session
                        bool confirmed = doc.RootElement.TryGetProperty("confirmed", out var yes) && yes.ValueKind == JsonValueKind.True;
                        if (game != null && confirmed)
                        {
                            var started = OfflineRecord.Start(game, OfflineWrapper.FindCli());
                            if (!started.Ok)
                            {
                                SafeSendWebMessage(JsonSerializer.Serialize(
                                    new { type = "error", gameId, message = started.Message },
                                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
                            }
                            await SendCurrentStateAsync(waitIfBusy: true);
                            if (started.Ok)
                            {
                                // a request nobody takes expires: say so without waiting for a rescan
                                _ = Task.Run(async () =>
                                {
                                    await Task.Delay(OfflineRequest.Lifetime + TimeSpan.FromSeconds(3));
                                    await SendCurrentStateAsync(waitIfBusy: true);
                                });
                            }
                        }
                    }
                    else if (action == "scan")
                    {
                        await SendCurrentStateAsync();
                    }
                    else if (action == "diagnose")
                    {
                        var report = await gameManager.DiagnoseAsync(driverBackend);
                        var diagJson = JsonSerializer.Serialize(new
                        {
                            type = "diagnostics",
                            report
                        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                        SafeSendWebMessage(diagJson);
                    }
                    else if (action == "save-settings")
                    {
                        var current = Shaderless.Core.SettingsManager.Load();
                        bool autoRecord = doc.RootElement.TryGetProperty("autoRecordAllGames", out var arProp)
                            ? arProp.GetBoolean()
                            : current.AutoRecordAllGames;
                        bool autoCompile = doc.RootElement.TryGetProperty("autoCompileOnExit", out var acProp)
                            ? acProp.GetBoolean()
                            : current.AutoCompileOnExit;
                        bool offlineUntested = doc.RootElement.TryGetProperty("offlineRecordUntested", out var ouProp) &&
                            ouProp.ValueKind is JsonValueKind.True or JsonValueKind.False
                            ? ouProp.GetBoolean()
                            : current.OfflineRecordUntested;
                        int maxCacheGb = current.EffectiveMaxCacheSizeGb;
                        if (doc.RootElement.TryGetProperty("maxCacheSizeGb", out var mcProp))
                        {
                            if (mcProp.ValueKind == JsonValueKind.Number && mcProp.TryGetInt32(out int parsedGb))
                                maxCacheGb = AppSettings.ClampMaxCacheSizeGb(parsedGb);
                            else if (mcProp.ValueKind == JsonValueKind.String && int.TryParse(mcProp.GetString(), out int strGb))
                                maxCacheGb = AppSettings.ClampMaxCacheSizeGb(strGb);
                        }

                        // If the user explicitly turns AutoRecordAllGames on, clear previous opt-outs only if requested, or preserve per-game opt-outs
                        var updated = current with
                        {
                            AutoRecordAllGames = autoRecord,
                            AutoCompileOnExit = autoCompile,
                            MaxCacheSizeGb = maxCacheGb,
                            OfflineRecordUntested = offlineUntested
                        };
                        Shaderless.Core.SettingsManager.Save(updated);
                        ProtonRunner.RefreshInstalledProtonShaderCacheSettings(updated);
                        await SendCurrentStateAsync(waitIfBusy: true);
                    }
                    else if (action == "compile")
                    {
                        string gameId = doc.RootElement.GetProperty("gameId").GetString()!;
                        bool recordedOnly = doc.RootElement.TryGetProperty("recordedOnly", out var roProp) && roProp.ValueKind == JsonValueKind.True;
                        var existing = lastKnownGames.FirstOrDefault(g => g.Id == gameId);
                        SafeSendWebMessage(JsonSerializer.Serialize(new
                        {
                            type = "progress", gameId, gameName = existing?.Name ?? "", processedShaders = 0, totalShaders = 0, percentage = 0,
                            currentAction = "Starting...", isComplete = false, failed = false, errorMessage = (string?)null
                        }));

                        GameInfo? game;
                        if (existing != null)
                        {
                            game = gameManager.RefreshSingleGameRecorderState(existing, driverBackend.Vendor);
                            lastKnownGames = lastKnownGames
                                .Select(g => g.Id == game.Id ? game : g)
                                .ToList();
                        }
                        else
                        {
                            var games = await gameManager.ScanAllGamesAsync(driverBackend);
                            lastKnownGames = games;
                            game = games.FirstOrDefault(g => g.Id == gameId);
                        }

                        if (game != null)
                        {
                            if (game.IsRunning)
                            {
                                SafeSendWebMessage(JsonSerializer.Serialize(new
                                {
                                    type = "progress",
                                    gameId = game.Id,
                                    gameName = game.Name,
                                    processedShaders = 0,
                                    totalShaders = 0,
                                    percentage = 0,
                                    currentAction = $"Close '{game.Name}' before compiling shaders.",
                                    isComplete = true,
                                    failed = true,
                                    errorMessage = $"'{game.Name}' is currently running."
                                }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
                                await SendCurrentStateAsync(waitIfBusy: true);
                            }
                            else
                            {
                                await RunGameCompilationAsync(game, recordedOnly: recordedOnly);
                            }
                        }
                    }
                    else if (action == "compile-all")
                    {
                        var games = await gameManager.ScanAllGamesAsync(driverBackend);
                        lastKnownGames = games;
                        var uncompiled = games
                            .Where(g => (g.State != CacheState.Cached || g.NewRecordedPsos > 0) && !g.NeedsRecordingFirst && !g.IsRunning)
                            .ToList();

                        int stopsBefore = stopRequests;
                        foreach (var game in uncompiled)
                        {
                            if (stopRequests != stopsBefore || shutdown.IsCancellationRequested) break;
                            await RunGameCompilationAsync(game);
                        }
                    }
                    else if (action is "cache-add" or "cache-replace" or "cache-undo")
                    {
                        string gameId = doc.RootElement.GetProperty("gameId").GetString()!;
                        var game = lastKnownGames.FirstOrDefault(g => g.Id == gameId);
                        if (game != null)
                        {
                            var options = new CacheApplyOptions
                            {
                                Yes = doc.RootElement.TryGetProperty("yes", out var yesProp) && yesProp.ValueKind == JsonValueKind.True
                            };
                            var result = action switch
                            {
                                "cache-add" => CompiledCache.Add(game, options),
                                "cache-replace" => CompiledCache.Replace(game, options),
                                _ => CompiledCache.Undo(game, options)
                            };
                            SendJson(new { type = "cache-result", gameId, action, status = result.Status.ToString(), result.Message });
                            if (result.Status != CacheApplyStatus.NeedsConfirmation)
                                await SendCurrentStateAsync(waitIfBusy: true);
                        }
                    }
                    else if (action == "clear-game")
                    {
                        string gameId = doc.RootElement.GetProperty("gameId").GetString()!;
                        var game = lastKnownGames.FirstOrDefault(g => g.Id == gameId);
                        if (game == null)
                        {
                            var games = await gameManager.ScanAllGamesAsync(driverBackend);
                            lastKnownGames = games;
                            game = games.FirstOrDefault(g => g.Id == gameId);
                        }
                        if (game != null)
                        {
                            await driverBackend.ClearGameCacheAsync(game.Id, game.Source, game.PrefixPath);
                        }
                        await SendCurrentStateAsync(waitIfBusy: true);
                    }
                    else if (action == "clear-cache" || action == "clear-all")
                    {
                        await driverBackend.ClearAllCachesAsync();
                        await SendCurrentStateAsync(waitIfBusy: true);
                    }
                    else if (action == "play")
                    {
                        string gameId = doc.RootElement.GetProperty("gameId").GetString()!;
                        var game = lastKnownGames.FirstOrDefault(g => g.Id == gameId);
                        if (game == null)
                        {
                            var games = await gameManager.ScanAllGamesAsync(driverBackend);
                            lastKnownGames = games;
                            game = games.FirstOrDefault(g => g.Id == gameId);
                        }

                        if (game == null)
                        {
                            SafeSendWebMessage(JsonSerializer.Serialize(new
                            {
                                type = "error",
                                gameId,
                                message = $"Game '{gameId}' was not found in installed libraries."
                            }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
                        }
                        else
                        {
                            // Refresh live running check right before launching
                            var freshGame = game with { IsRunning = ProtonRunner.IsGameRunning(game) };
                            bool isCompilingThis = string.Equals(activeCompilingGameId, freshGame.Id, StringComparison.Ordinal);
                            var launchResult = GameLauncher.Launch(freshGame, isCompiling: isCompilingThis);
                            if (!launchResult.Ok)
                            {
                                SafeSendWebMessage(JsonSerializer.Serialize(new
                                {
                                    type = "error",
                                    gameId = freshGame.Id,
                                    message = launchResult.Message
                                }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
                                if (freshGame.IsRunning)
                                {
                                    await SendCurrentStateAsync(waitIfBusy: true);
                                }
                            }
                            else
                            {
                                SafeSendWebMessage(JsonSerializer.Serialize(new
                                {
                                    type = "launched",
                                    gameId = freshGame.Id,
                                    gameName = freshGame.Name,
                                    message = launchResult.Message
                                }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
                            }
                        }
                    }
                    else if (action == "toggle-recorder")
                    {
                        string gameId = doc.RootElement.GetProperty("gameId").GetString()!;
                        var game = lastKnownGames.FirstOrDefault(g => g.Id == gameId);
                        if (game == null)
                        {
                            var games = await gameManager.ScanAllGamesAsync(driverBackend);
                            lastKnownGames = games;
                            game = games.FirstOrDefault(g => g.Id == gameId);
                        }
                        if (game != null)
                        {
                            string? error = null;
                            try
                            {
                                bool currentlyInstalled = RecorderManager.IsInstalled(game);
                                if (currentlyInstalled)
                                {
                                    RecorderManager.Uninstall(game);
                                    Shaderless.Core.SettingsManager.SetGameAutoRecordOptOut(game.Id, optOut: true);
                                }
                                else
                                {
                                    RecorderManager.Install(game);
                                    Shaderless.Core.SettingsManager.SetGameAutoRecordOptOut(game.Id, optOut: false);
                                }
                            }
                            catch (Exception ex) { error = ex.Message; }

                            var updatedGame = gameManager.RefreshSingleGameRecorderState(game, driverBackend.Vendor);
                            lastKnownGames = lastKnownGames
                                .Select(g => g.Id == updatedGame.Id ? updatedGame : g)
                                .ToList();

                            if (error != null)
                            {
                                SafeSendWebMessage(JsonSerializer.Serialize(
                                    new { type = "error", gameId, message = error },
                                    new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
                            }

                            SafeSendWebMessage(JsonSerializer.Serialize(
                                new { type = "game-updated", game = updatedGame },
                                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
                        }
                    }
                }
                catch (Exception ex)
                {
                    Shaderless.Core.CrashLogger.LogException(ex, "Shaderless.App WebMessageHandler");
                    Console.Error.WriteLine($"Error handling UI message: {ex.Message}");
                }
            });
        });

        // Loop initial dispatch until UI acknowledges receipt
        Task.Run(async () =>
        {
            for (int i = 0; i < 5 && !clientAcknowledged; i++)
            {
                await Task.Delay(300 + (i * 200));
                if (!clientAcknowledged)
                {
                    await SendCurrentStateAsync();
                }
            }
        });

        void StopCompiler()
        {
            shutdown.Cancel();
            CompilerProcesses.KillAll();
            // the compile puts its temporary files back before it lets go of the lock
            if (compileLock.Wait(TimeSpan.FromSeconds(20))) compileLock.Release();
        }

        var signals = new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP }
            .Select(signal => PosixSignalRegistration.Create(signal, context =>
            {
                context.Cancel = true;
                try { StopCompiler(); }
                finally { Environment.Exit(0); }
            }))
            .ToList();

        window.LoadRawString(UiAssets.GetHtml());
        window.WaitForClose();
        configWatchCts.Cancel();
        StopCompiler();
        signals.ForEach(s => s.Dispose());
    }
}
