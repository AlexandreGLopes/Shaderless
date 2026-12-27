using System.Diagnostics;
using System.Text;
using Shaderless.Core.Games;
using Shaderless.Core.Models;
using Shaderless.Engine.Planning;

namespace Shaderless.Tests;

/// <summary>Section 5.10 of docs/offline-eac-session.md: Offline Record for EasyAntiCheat games outside the catalog.</summary>
[TestClass]
public class OfflineUntestedTests
{
    const string AppId = "999001";
    static readonly AppSettings On = new(OfflineRecordUntested: true);
    static readonly AppSettings Off = new();

    string _root = null!, _data = null!, _install = null!, _exeDir = null!, _proc = null!, _native = null!, _prefix = null!, _user = null!;
    FileStream? _wrapperLock;

    [TestInitialize]
    public void Init()
    {
        _root = Directory.CreateTempSubdirectory("shaderless-untested-").FullName;
        _data = Path.Combine(_root, "data");
        Directory.CreateDirectory(_data);
        Shaderless.Core.AppPaths.TestDataDirOverride = _data;
        var steamapps = Path.Combine(_root, "steamapps");
        _install = Path.Combine(steamapps, "common", "Some Game");
        _exeDir = Path.Combine(_install, "Game");
        _proc = Path.Combine(_root, "proc");
        _native = Path.Combine(_root, "native");
        _prefix = Path.Combine(steamapps, "compatdata", AppId, "pfx");
        _user = Path.Combine(_prefix, "drive_c", "users", "steamuser");
        Write(Path.Combine(_exeDir, "game.exe"), "MZ game");
        Write(Path.Combine(_exeDir, "launcher.exe"), "MZ eac launcher");
        Write(Path.Combine(_exeDir, "EasyAntiCheat", "settings.json"), "{\"executable\": \"game.exe\"}");
        Write(Path.Combine(steamapps, $"appmanifest_{AppId}.acf"), "\"installdir\" \"Some Game\"\n\"buildid\" \"5\"");
        Write(Path.Combine(_user, "AppData", "Roaming", "SomeGame", "save.dat"), "SAVE");
        Write(Path.Combine(_proc, "1", "cmdline"), "/sbin/init\0");
        Write(Path.Combine(_native, "d3d12.dll"), "MZ Shaderless_StartWarm ");
        File.AppendAllText(Path.Combine(_native, "d3d12.dll"), "offline-eac", Encoding.Unicode);
        Write(Path.Combine(_native, "dxgi.dll"), "MZ Shaderless_StartWarm");
    }

    [TestCleanup]
    public void Cleanup()
    {
        _wrapperLock?.Dispose();
        Shaderless.Core.AppPaths.TestDataDirOverride = null;
        Directory.Delete(_root, true);
    }

    static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    GameInfo Game(string id = AppId, bool flatpak = false) => new(id, "Some Game", GameSource.Steam, _install, Path.Combine(_exeDir, "game.exe"),
        _prefix, null, GameEngine.Unknown, CacheState.NeedsCompilation, 0, 0, null, IsFlatpak: flatpak);

    void Settings(string json) => Write(Path.Combine(_exeDir, "EasyAntiCheat", "settings.json"), json);

    // ---- the resolver ----

    [TestMethod]
    public void Catalog_games_stay_tested_whatever_the_option_says()
    {
        var tested = Game("2622380");
        foreach (var settings in new[] { On, Off })
        {
            var entry = OfflineEacResolver.Resolve(tested, settings)!;
            Assert.IsTrue(entry.Tested);
            Assert.AreEqual("Game/nightreign.exe", entry.Exe);
            Assert.AreEqual("tested", OfflineEacResolver.Kind(tested, settings));
        }
    }

    [TestMethod]
    public void Untested_game_resolves_only_with_the_option_on()
    {
        Assert.IsNull(OfflineEacResolver.Resolve(Game(), Off));
        Assert.IsNull(OfflineEacResolver.Kind(Game(), Off));
        var entry = OfflineEacResolver.Resolve(Game(), On)!;
        Assert.IsFalse(entry.Tested);
        Assert.AreEqual("Game/game.exe", entry.Exe);
        Assert.IsNull(entry.Launcher);
        Assert.IsNull(entry.Saves);
        Assert.AreEqual("untested", OfflineEacResolver.Kind(Game(), On));
    }

    [TestMethod]
    public void Option_is_read_from_the_settings_file_by_default()
    {
        Assert.IsNull(OfflineEacResolver.Resolve(Game()));
        Shaderless.Core.SettingsManager.Save(On);
        Assert.IsNotNull(OfflineEacResolver.Resolve(Game()));
    }

    [TestMethod]
    public void Settings_with_a_bom_backslashes_and_lowercase_folder_are_read()
    {
        File.WriteAllBytes(Path.Combine(_exeDir, "EasyAntiCheat", "settings.json"),
            [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("{\r\n\t\"Executable\"\t: \"game.exe\"\r\n}")]);
        Assert.AreEqual("Game/game.exe", OfflineEacResolver.Resolve(Game(), On)!.Exe);

        // the way LOTF writes it: Settings.json, relative to the folder that holds EasyAntiCheat, with backslashes
        Directory.Delete(Path.Combine(_exeDir, "EasyAntiCheat"), true);
        Write(Path.Combine(_install, "easyanticheat", "Settings.json"), "{\"executable\": \"Game\\\\game.exe\"}");
        Assert.AreEqual("Game/game.exe", OfflineEacResolver.Resolve(Game(), On)!.Exe);
    }

    [TestMethod]
    public void Two_settings_files_are_refused()
    {
        Write(Path.Combine(_install, "EasyAntiCheat", "settings.json"), "{\"executable\": \"Game/game.exe\"}");
        Assert.IsNull(OfflineEacResolver.Resolve(Game(), On));
    }

    [TestMethod]
    public void Settings_deeper_than_the_first_level_are_not_looked_at()
    {
        Directory.Delete(Path.Combine(_exeDir, "EasyAntiCheat"), true);
        Write(Path.Combine(_exeDir, "Bin", "EasyAntiCheat", "settings.json"), "{\"executable\": \"game.exe\"}");
        Assert.IsNull(OfflineEacResolver.Resolve(Game(), On));
    }

    [TestMethod]
    public void Executable_outside_missing_or_not_an_exe_is_refused()
    {
        foreach (var executable in new[] { "../../outside.exe", "..\\..\\outside.exe", "/etc/passwd.exe", "missing.exe", "game.dll", "" })
        {
            Write(Path.Combine(_install, "outside.exe"), "MZ");
            Write(Path.Combine(_exeDir, "game.dll"), "MZ");
            Settings($"{{\"executable\": \"{executable.Replace("\\", "\\\\")}\"}}");
            Assert.IsNull(OfflineEacResolver.Resolve(Game(), On), executable);
        }
        Settings("{\"nothing\": 1}");
        Assert.IsNull(OfflineEacResolver.Resolve(Game(), On));
        Settings("not json");
        Assert.IsNull(OfflineEacResolver.Resolve(Game(), On));
    }

    [TestMethod]
    public void Executable_that_leaves_the_install_with_dotdot_is_refused_even_if_it_exists()
    {
        Write(Path.Combine(_root, "elsewhere.exe"), "MZ");
        Settings("{\"executable\": \"../../../../elsewhere.exe\"}");
        Assert.IsNull(OfflineEacResolver.Resolve(Game(), On));
    }

    [TestMethod]
    public void Flatpak_and_non_native_ids_are_refused()
    {
        Assert.IsNull(OfflineEacResolver.Resolve(Game(flatpak: true), On));
        Assert.IsNull(OfflineEacResolver.Resolve(Game("flatpak_" + AppId), On));
        Assert.IsNull(OfflineEacResolver.Resolve(Game("heroic-xyz"), On));
        Assert.IsNull(OfflineEacResolver.Resolve(Game() with { Source = GameSource.Heroic }, On));
    }

    // ---- a session of an untested game ----

    OfflinePrepareOptions Options(params string[] commandExes) => new()
    {
        ProcRoot = _proc, NativeDir = _native, Settings = On, CommandExes = commandExes,
    };

    string Launcher => Path.Combine(_exeDir, "launcher.exe");

    void Request()
    {
        OfflineSessionStore.WriteEntry(AppId, OfflineEacResolver.Resolve(Game(), On)!);
        OfflineSessionStore.WriteRequest(new OfflineRequest(AppId, AppId, _install, _prefix, "/x/shaderless-cli", DateTimeOffset.UtcNow));
    }

    OfflinePrepareResult Prepare(params string[] commandExes)
    {
        Directory.CreateDirectory(OfflineSessionStore.StateDir(AppId));
        _wrapperLock ??= new FileStream(OfflineSessionStore.WrapperLockPath(AppId), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        return OfflinePrepare.Run(AppId, Options(commandExes));
    }

    OfflineCleanupResult Clean() => OfflineCleanup.Clean(AppId,
        new OfflineCleanupOptions { ProcRoot = _proc, Wait = TimeSpan.Zero, FromWrapper = true });

    string Tree() => string.Join("|", OfflineSnapshot.Take(_install).Select(f => f.Path + ":" + f.Size).Order());

    [TestMethod]
    public void Untested_session_is_prepared_with_the_launcher_from_steams_command_and_cleaned()
    {
        string before = Tree();
        Request();
        var result = Prepare("/home/u/.steam/proton/proton.exe", Launcher);
        Assert.AreEqual(OfflinePrepareStatus.Prepared, result.Status, string.Join("; ", result.Messages));
        Assert.AreEqual(Launcher, result.Launcher);
        Assert.AreEqual(Path.Combine(_exeDir, "game.exe"), result.Exe);

        var journal = OfflineSessionStore.ReadJournal(AppId).Journal!;
        Assert.IsFalse(journal.Entry!.Tested);
        Assert.AreEqual("Game/game.exe", journal.Entry.Exe);
        CollectionAssert.AreEqual(new[] { "AppData" }, journal.Entry.SaveFolders!.ToArray());
        Assert.IsTrue(File.Exists(Path.Combine(_exeDir, "d3d12.dll")));

        Assert.AreEqual(OfflineCleanupStatus.Cleaned, Clean().Status);
        Assert.AreEqual(before, Tree());
        Assert.IsFalse(OfflineSessionStore.HasJournal(AppId));
    }

    [TestMethod]
    public void Launcher_must_be_one_path_inside_the_install_that_is_not_the_exe()
    {
        string before = Tree();
        Write(Path.Combine(_install, "other.exe"), "MZ");
        before = Tree();
        var cases = new (string[] Exes, string Name)[]
        {
            ([], "zero"),
            (["/home/u/proton.exe", "/x/other.exe"], "none inside the install"),
            ([Launcher, Path.Combine(_install, "other.exe")], "two"),
            ([Path.Combine(_exeDir, "game.exe")], "the exe itself"),
            ([Launcher, Path.Combine(_exeDir, "game.exe")], "launcher and exe"),
        };
        foreach (var (exes, name) in cases)
        {
            Request();
            var result = Prepare(exes);
            Assert.AreEqual(OfflinePrepareStatus.Failed, result.Status, name);
            Assert.IsTrue(result.Messages.Any(m => m.Contains("launcher", StringComparison.OrdinalIgnoreCase)), $"{name}: {string.Join("; ", result.Messages)}");
            Assert.AreEqual(before, Tree(), name);
            Assert.IsFalse(OfflineSessionStore.HasJournal(AppId), name);
        }
        Assert.IsFalse(Directory.Exists(Path.Combine(RecorderManager.GameDir(AppId), "save-backups")));
    }

    /// <summary>Debian and Ubuntu: the scan says ~/.steam/steam/..., Steam's command says ~/.steam/debian-installation/...</summary>
    [TestMethod]
    public void Launcher_is_found_when_steams_command_reaches_the_library_through_a_link()
    {
        string link = Path.Combine(_root, "steam-link");
        Directory.CreateSymbolicLink(link, _root);
        string viaLink = Path.Combine(link, Path.GetRelativePath(_root, Launcher));
        string before = Tree();
        Request();
        var result = Prepare("/home/u/.steam/proton/proton.exe", viaLink);
        Assert.AreEqual(OfflinePrepareStatus.Prepared, result.Status, string.Join("; ", result.Messages));
        Assert.AreEqual(viaLink, result.Launcher, "the launcher is returned as Steam's command spells it");
        Assert.AreEqual(OfflineCleanupStatus.Cleaned, Clean().Status);
        Assert.AreEqual(before, Tree());
    }

    [TestMethod]
    public void The_exe_reached_through_a_link_is_still_the_exe()
    {
        string link = Path.Combine(_root, "steam-link");
        Directory.CreateSymbolicLink(link, _root);
        string before = Tree();
        Request();
        var result = Prepare(Path.Combine(link, Path.GetRelativePath(_root, Path.Combine(_exeDir, "game.exe"))));
        Assert.AreEqual(OfflinePrepareStatus.Failed, result.Status);
        Assert.IsTrue(result.Messages.Any(m => m.Contains("already runs the game's exe", StringComparison.Ordinal)), string.Join("; ", result.Messages));
        Assert.AreEqual(before, Tree());
    }

    [TestMethod]
    public void The_same_launcher_given_twice_is_one_candidate()
    {
        Request();
        Assert.AreEqual(OfflinePrepareStatus.Prepared, Prepare(Launcher, Launcher).Status);
    }

    [TestMethod]
    public void Option_off_at_prepare_refuses_without_touching_anything()
    {
        string before = Tree();
        Request();
        Directory.CreateDirectory(OfflineSessionStore.StateDir(AppId));
        _wrapperLock ??= new FileStream(OfflineSessionStore.WrapperLockPath(AppId), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var result = OfflinePrepare.Run(AppId, Options(Launcher) with { Settings = Off });
        Assert.AreEqual(OfflinePrepareStatus.Failed, result.Status);
        Assert.AreEqual(before, Tree());
        Assert.IsFalse(OfflineSessionStore.HasJournal(AppId));
    }

    [TestMethod]
    public void Settings_changed_since_the_request_refuses()
    {
        Request();
        Write(Path.Combine(_exeDir, "other.exe"), "MZ");
        Settings("{\"executable\": \"other.exe\"}");
        var result = Prepare(Launcher);
        Assert.AreEqual(OfflinePrepareStatus.Failed, result.Status);
        Assert.IsTrue(result.Messages.Any(m => m.Contains("changed since the request")), string.Join("; ", result.Messages));
    }

    [TestMethod]
    public void Option_turned_off_or_settings_changed_mid_session_never_stops_the_cleanup()
    {
        string before = Tree();
        Request();
        Assert.AreEqual(OfflinePrepareStatus.Prepared, Prepare(Launcher).Status);
        Shaderless.Core.SettingsManager.Save(Off);
        Settings("{\"executable\": \"somewhere-else.exe\"}");
        var result = Clean();
        Assert.AreEqual(OfflineCleanupStatus.Cleaned, result.Status, string.Join("; ", result.Messages));
        Settings("{\"executable\": \"game.exe\"}");
        Assert.AreEqual(before, Tree());
        Assert.IsFalse(OfflineSessionStore.HasJournal(AppId));
    }

    [TestMethod]
    public void A_pending_session_stays_visible_and_blocks_with_the_option_off()
    {
        Request();
        Assert.AreEqual(OfflinePrepareStatus.Prepared, Prepare(Launcher).Status);
        Shaderless.Core.SettingsManager.Save(Off);
        CollectionAssert.Contains(OfflineSessionStore.KnownAppIds().ToArray(), AppId);
        Assert.IsNotNull(OfflineSessionGuard.BlockReason(Game()));
        Assert.IsTrue(OfflineSessionGuard.IsBlockedFolder(_exeDir));
        Assert.IsTrue(OfflineEacResolver.IsCapableOrPending(Game()));
        var status = OfflineStatus.Read(null, new OfflineCleanupOptions { ProcRoot = _proc, Wait = TimeSpan.Zero, LockWait = TimeSpan.Zero });
        // the wrapper lock is held by this test, so the app only sees an active launch
        Assert.AreEqual(AppId, status.Single().AppId);
    }

    [TestMethod]
    public void Unreadable_journal_is_recovered_through_entry_json()
    {
        string before = Tree();
        Request();
        Assert.AreEqual(OfflinePrepareStatus.Prepared, Prepare(Launcher).Status);
        _wrapperLock!.Dispose();
        _wrapperLock = null;
        File.WriteAllText(OfflineSessionStore.JournalPath(AppId), "{ not json");
        Shaderless.Core.SettingsManager.Save(Off);

        Assert.AreEqual("Game/game.exe", OfflineSessionStore.SessionEntry(AppId)!.Exe);
        Assert.IsTrue(OfflineSessionGuard.IsBlockedFolder(_exeDir));   // by the exe the entry names
        var options = new OfflineRecoverOptions
        {
            Cleanup = new() { ProcRoot = _proc, Wait = TimeSpan.Zero, LockWait = TimeSpan.Zero },
            FindInstall = _ => _install,
        };
        var preview = OfflineCleanup.Recover(AppId, false, options);
        Assert.IsFalse(preview.Ended);
        Assert.IsTrue(preview.Messages.Any(m => m.Contains("d3d12.dll")), string.Join("; ", preview.Messages));
        var done = OfflineCleanup.Recover(AppId, true, options);
        Assert.IsTrue(done.Ended, string.Join("; ", done.Messages));
        Assert.AreEqual(before, Tree());
    }

    [TestMethod]
    public void Without_a_journal_or_entry_an_untested_game_is_unknown_to_recover()
    {
        Assert.IsNull(OfflineSessionStore.SessionEntry(AppId));
        var result = OfflineCleanup.Recover(AppId, false);
        Assert.IsFalse(result.Ended);
    }

    [TestMethod]
    public void Start_writes_entry_json_with_the_request_and_only_for_untested_games()
    {
        var started = OfflineRecord.Start(Game(), CliFile(), new OfflineRecordOptions
        {
            ProcRoot = _proc, NativeDir = _native, Settings = On, CommandExists = _ => true, ProcessStarter = _ => (true, null),
        });
        Assert.IsTrue(started.Ok, started.Message);
        Assert.AreEqual("Game/game.exe", OfflineSessionStore.ReadEntry(AppId)!.Exe);
        Assert.IsFalse(OfflineSessionStore.ReadEntry(AppId)!.Tested);
        Assert.IsNotNull(OfflineSessionStore.ReadRequest(AppId));

        var refused = OfflineRecord.Start(Game("1234"), CliFile(), new OfflineRecordOptions { Settings = On });
        Assert.IsFalse(refused.Ok);
        OfflineSessionStore.DeleteRequest(AppId);
        var off = OfflineRecord.Start(Game(), CliFile(), new OfflineRecordOptions { ProcRoot = _proc, NativeDir = _native, Settings = Off });
        Assert.IsFalse(off.Ok);
    }

    string CliFile()
    {
        string cli = Path.Combine(_root, "shaderless-cli");
        File.WriteAllText(cli, "#!/bin/sh\n");
        return cli;
    }

    // ---- saves ----

    [TestMethod]
    public void Backup_copies_the_three_folders_without_caches_links_or_microsoft_folders()
    {
        Write(Path.Combine(_user, "Documents", "My Games", "SomeGame", "settings.ini"), "DOC");
        Write(Path.Combine(_user, "Saved Games", "SomeGame", "slot1.sav"), "SG");
        Write(Path.Combine(_user, "AppData", "Local", "Temp", "junk.tmp"), "x");
        Write(Path.Combine(_user, "AppData", "Local", "Microsoft", "Windows", "x.dat"), "x");
        Write(Path.Combine(_user, "AppData", "LocalLow", "Microsoft", "x.dat"), "x");
        Write(Path.Combine(_user, "AppData", "Local", "D3DSCache", "x.bin"), "x");
        Write(Path.Combine(_user, "AppData", "Local", "NVIDIA", "x.bin"), "x");
        Write(Path.Combine(_user, "AppData", "Local", "AMD", "x.bin"), "x");
        Write(Path.Combine(_user, "AppData", "Local", "SomeGame", "GPUCache", "x.bin"), "x");
        Write(Path.Combine(_user, "AppData", "Local", "SomeGame", "Cache", "x.bin"), "x");
        Write(Path.Combine(_user, "AppData", "Local", "SomeGame", "shadercache", "x.bin"), "x");
        Write(Path.Combine(_user, "AppData", "Local", "SomeGame", "CEF", "x.bin"), "x");
        Write(Path.Combine(_user, "AppData", "Local", "SomeGame", "keep.cfg"), "KEEP");
        Write(Path.Combine(_root, "host-secret", "secret.txt"), "SECRET");
        Directory.CreateSymbolicLink(Path.Combine(_user, "AppData", "Roaming", "SomeGame", "link-dir"), Path.Combine(_root, "host-secret"));
        File.CreateSymbolicLink(Path.Combine(_user, "AppData", "Roaming", "SomeGame", "link-file"), Path.Combine(_root, "host-secret", "secret.txt"));

        Request();
        Assert.AreEqual(OfflinePrepareStatus.Prepared, Prepare(Launcher).Status);
        var backup = Directory.GetDirectories(Path.Combine(RecorderManager.GameDir(AppId), "save-backups")).Single();
        var files = Directory.EnumerateFileSystemEntries(backup, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(backup, f).Replace('\\', '/')).Order().ToList();
        CollectionAssert.AreEqual(new[]
        {
            "AppData", "AppData/Local", "AppData/Local/SomeGame", "AppData/Local/SomeGame/keep.cfg",
            "AppData/LocalLow", "AppData/Roaming", "AppData/Roaming/SomeGame", "AppData/Roaming/SomeGame/save.dat",
            "Documents", "Documents/My Games", "Documents/My Games/SomeGame", "Documents/My Games/SomeGame/settings.ini",
            "Saved Games", "Saved Games/SomeGame", "Saved Games/SomeGame/slot1.sav",
        }.Order().ToArray(), files);
        CollectionAssert.AreEqual(new[] { "AppData", "Documents", "Saved Games" },
            OfflineSessionStore.ReadJournal(AppId).Journal!.Entry!.SaveFolders!.ToArray());
    }

    [TestMethod]
    public void A_root_that_is_a_link_is_not_followed()
    {
        Write(Path.Combine(_root, "host-docs", "private.txt"), "PRIVATE");
        Directory.CreateSymbolicLink(Path.Combine(_user, "Documents"), Path.Combine(_root, "host-docs"));
        Request();
        Assert.AreEqual(OfflinePrepareStatus.Prepared, Prepare(Launcher).Status);
        var backup = Directory.GetDirectories(Path.Combine(RecorderManager.GameDir(AppId), "save-backups")).Single();
        Assert.IsFalse(Directory.Exists(Path.Combine(backup, "Documents")));
        CollectionAssert.AreEqual(new[] { "AppData" }, OfflineSessionStore.ReadJournal(AppId).Journal!.Entry!.SaveFolders!.ToArray());
    }

    [TestMethod]
    public void No_save_folders_is_not_an_error()
    {
        Directory.Delete(Path.Combine(_user, "AppData"), true);
        Request();
        var result = Prepare(Launcher);
        Assert.AreEqual(OfflinePrepareStatus.Prepared, result.Status, string.Join("; ", result.Messages));
        Assert.AreEqual(0, OfflineSessionStore.ReadJournal(AppId).Journal!.Entry!.SaveFolders!.Count);
    }

    [TestMethod]
    public void Over_two_gib_refuses_with_the_size_and_the_biggest_folders_and_opens_nothing()
    {
        string before = Tree();
        foreach (var (folder, gib) in new[] { ("Alpha", 1L), ("Beta", 2L), ("Gamma", 1L) })
        {
            string big = Path.Combine(_user, "AppData", "Local", folder, "data.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(big)!);
            using var f = File.Create(big);
            f.SetLength(gib << 30);   // sparse
        }
        Write(Path.Combine(_user, "AppData", "Local", "Tiny", "a.txt"), "a");
        Request();
        var result = Prepare(Launcher);
        Assert.AreEqual(OfflinePrepareStatus.Failed, result.Status);
        string message = string.Join("; ", result.Messages);
        StringAssert.Contains(message, "4.0 GiB");
        StringAssert.Contains(message, "AppData/Local/Beta");
        StringAssert.Contains(message, "AppData/Local/Alpha");
        StringAssert.Contains(message, "AppData/Local/Gamma");
        Assert.IsFalse(message.Contains("Tiny"));
        Assert.AreEqual(before, Tree());
        Assert.IsFalse(OfflineSessionStore.HasJournal(AppId));
        Assert.IsFalse(Directory.Exists(Path.Combine(RecorderManager.GameDir(AppId), "save-backups")));
    }

    [TestMethod]
    public void Exactly_the_limit_is_accepted()
    {
        string big = Path.Combine(_user, "Documents", "big.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(big)!);
        using (var f = File.Create(big)) f.SetLength(OfflineSaves.Limit - 4);   // plus the 4 bytes of save.dat
        Assert.AreEqual(OfflineSaves.Limit, OfflineSaves.Measure(_user).Bytes);
    }

    [TestMethod]
    public void Only_the_last_two_backups_of_an_untested_game_are_kept()
    {
        for (int i = 0; i < 4; i++)
        {
            Request();
            Assert.AreEqual(OfflinePrepareStatus.Prepared, Prepare(Launcher).Status);
            Assert.AreEqual(OfflineCleanupStatus.Cleaned, Clean().Status);
        }
        Assert.AreEqual(2, Directory.GetDirectories(Path.Combine(RecorderManager.GameDir(AppId), "save-backups")).Length);
    }

    // ---- the wrapper ----

    string Wrapper(out string bin)
    {
        bin = Path.Combine(_data, "bin");
        Directory.CreateDirectory(bin);
        string script = Path.Combine(bin, "steam-launch.sh");
        File.WriteAllText(script, OfflineWrapper.Script());
        File.SetUnixFileMode(script, (UnixFileMode)0b111_101_101);
        return script;
    }

    (int Code, string Out) RunWrapper(string script, params string[] args)
    {
        var psi = new ProcessStartInfo("/usr/bin/env") { RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("bash");
        psi.ArgumentList.Add(script);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output);
    }

    string[] GameCommand(string marker, string appIdArg) =>
        ["/bin/sh", "-c", "echo \"$@\" > \"$0\"", marker, "/x/Some Game/Game/launcher.exe", appIdArg];

    [TestMethod]
    public void Wrapper_runs_the_game_at_once_without_a_state_folder_or_with_an_id_that_is_not_digits()
    {
        string script = Wrapper(out _);
        foreach (var id in new[] { AppId, "12a", "../x", "", "1 2", "٣" })
        {
            string marker = Path.Combine(_root, "ran-" + Guid.NewGuid().ToString("N"));
            var (code, _) = RunWrapper(script, GameCommand(marker, $"AppId={id}"));
            Assert.AreEqual(0, code, id);
            Assert.IsTrue(File.Exists(marker), $"the game must have run for '{id}'");
        }
        Assert.IsFalse(Directory.Exists(Path.Combine(_data, "offline")), "nothing may be created");
        Assert.IsFalse(Directory.Exists(Path.Combine(_data, "x")));
    }

    [TestMethod]
    public void Wrapper_with_an_empty_state_folder_still_just_runs_the_game()
    {
        string script = Wrapper(out _);
        Directory.CreateDirectory(OfflineSessionStore.StateDir(AppId));
        string marker = Path.Combine(_root, "ran");
        Assert.AreEqual(0, RunWrapper(script, GameCommand(marker, $"AppId={AppId}")).Code);
        Assert.IsTrue(File.Exists(marker));
        Assert.IsFalse(File.Exists(OfflineSessionStore.WrapperLockPath(AppId)), "no lock without a request or a journal");
    }

    [TestMethod]
    public void Wrapper_passes_every_exe_argument_to_prepare_and_swaps_the_launcher()
    {
        if (!File.Exists("/usr/bin/flock") && !File.Exists("/bin/flock")) Assert.Inconclusive("flock isn't installed");
        string script = Wrapper(out var bin);
        string log = Path.Combine(_root, "cli.log");
        string cli = Path.Combine(_root, "fake-cli.sh");
        File.WriteAllText(cli, $"""
            #!/usr/bin/env bash
            printf '%s\n' "$*" >> "{log}"
            for a in "$@"; do printf '[%s]' "$a" >> "{log}.args"; done; echo >> "{log}.args"
            if [ "$1" = offline-prepare ]; then
                echo 'shaderless-session:nonce=0123456789abcdef0123456789abcdef'
                echo 'shaderless-session:launcher=/x/Some Game/Game/launcher.exe'
                echo 'shaderless-session:exe=/x/Some Game/Game/game.exe'
            fi
            exit 0
            """);
        File.SetUnixFileMode(cli, (UnixFileMode)0b111_101_101);
        File.WriteAllText(Path.Combine(bin, "cli-path"), cli + "\n");
        Directory.CreateDirectory(OfflineSessionStore.StateDir(AppId));
        OfflineSessionStore.WriteRequest(new OfflineRequest(AppId, AppId, _install, _prefix, cli, DateTimeOffset.UtcNow));

        string marker = Path.Combine(_root, "ran");
        var (code, output) = RunWrapper(script, GameCommand(marker, $"AppId={AppId}"));
        Assert.AreEqual(0, code, output);
        StringAssert.Contains(File.ReadAllText(log + ".args"), "[offline-prepare][999001][--command-exe][/x/Some Game/Game/launcher.exe]\n");
        Assert.AreEqual("/x/Some Game/Game/game.exe AppId=999001", File.ReadAllText(marker).Trim());
        StringAssert.Contains(File.ReadAllText(log), "offline-cleanup 999001 --from-wrapper");
    }
}
