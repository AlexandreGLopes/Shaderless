using System.Text;
using Shaderless.Core.Games;
using Shaderless.Core.Models;
using Shaderless.Engine.Planning;

namespace Shaderless.Tests;

/// <summary>Sections 5.4 (files), 5.5 and the request side of 5.8/5.9: offline-prepare, offline-record and the app's status.</summary>
[TestClass]
public class OfflinePhase3PrepareTests
{
    const string AppId = "2622380";

    string _root = null!, _data = null!, _install = null!, _exeDir = null!, _proc = null!, _native = null!, _prefix = null!;
    IReadOnlyList<OfflineFileEntry> _original = null!;
    FileStream? _wrapperLock;

    [TestInitialize]
    public void Init()
    {
        _root = Directory.CreateTempSubdirectory("shaderless-prep-").FullName;
        _data = Path.Combine(_root, "data");
        Directory.CreateDirectory(_data);
        Shaderless.Core.AppPaths.TestDataDirOverride = _data;
        var steamapps = Path.Combine(_root, "steamapps");
        _install = Path.Combine(steamapps, "common", "ELDEN RING NIGHTREIGN");
        _exeDir = Path.Combine(_install, "Game");
        _proc = Path.Combine(_root, "proc");
        _native = Path.Combine(_root, "native");
        _prefix = Path.Combine(steamapps, "compatdata", AppId, "pfx");
        Write(Path.Combine(_exeDir, "nightreign.exe"), "MZ game");
        Write(Path.Combine(_exeDir, "start_protected_game.exe"), "MZ eac");
        Write(Path.Combine(_exeDir, "EasyAntiCheat", "settings.json"), "{}");
        Write(Path.Combine(steamapps, $"appmanifest_{AppId}.acf"), "\"installdir\" \"ELDEN RING NIGHTREIGN\"\n\"buildid\" \"5\"");
        Write(Path.Combine(_prefix, "drive_c", "users", "steamuser", "AppData", "Roaming", "Nightreign", "1", "save.sl2"), "SAVE");
        Write(Path.Combine(_proc, "1", "cmdline"), "/sbin/init\0");
        Write(Path.Combine(_native, "d3d12.dll"), "MZ Shaderless_StartWarm ");
        File.AppendAllText(Path.Combine(_native, "d3d12.dll"), "offline-eac", Encoding.Unicode);
        Write(Path.Combine(_native, "dxgi.dll"), "MZ Shaderless_StartWarm");
        _original = OfflineSnapshot.Take(_install);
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

    GameInfo Game() => new(AppId, "ELDEN RING NIGHTREIGN", GameSource.Steam, _install, Path.Combine(_exeDir, "nightreign.exe"),
        _prefix, null, GameEngine.FromSoftware, CacheState.NeedsCompilation, 0, 0, null);

    void Request(DateTimeOffset? at = null, string? install = null)
    {
        OfflineSessionStore.WriteRequest(new OfflineRequest(AppId, AppId, install ?? _install, _prefix, "/x/shaderless-cli",
            at ?? DateTimeOffset.UtcNow));
    }

    void HoldWrapperLock()
    {
        Directory.CreateDirectory(OfflineSessionStore.StateDir(AppId));
        _wrapperLock ??= new FileStream(OfflineSessionStore.WrapperLockPath(AppId), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    OfflinePrepareOptions Options(Action<string>? checkpoint = null, bool cleanUp = true) =>
        new() { ProcRoot = _proc, NativeDir = _native, Checkpoint = checkpoint, CleanUpOnFailure = cleanUp };

    OfflinePrepareResult Prepare(Action<string>? checkpoint = null, bool cleanUp = true)
    {
        HoldWrapperLock();
        return OfflinePrepare.Run(AppId, Options(checkpoint, cleanUp));
    }

    OfflineCleanupResult Clean() => OfflineCleanup.Clean(AppId,
        new OfflineCleanupOptions { ProcRoot = _proc, Wait = TimeSpan.Zero, FromWrapper = true });

    void AssertUntouched()
    {
        CollectionAssert.AreEquivalent(_original.ToArray(), OfflineSnapshot.Take(_install).ToArray());
        Assert.IsFalse(OfflineSessionStore.HasJournal(AppId));
    }

    [TestMethod]
    public void Prepares_then_cleanup_restores()
    {
        Request();
        var result = Prepare();
        Assert.AreEqual(OfflinePrepareStatus.Prepared, result.Status, string.Join("; ", result.Messages));
        Assert.AreEqual(Path.Combine(_exeDir, "start_protected_game.exe"), result.Launcher);
        Assert.AreEqual(Path.Combine(_exeDir, "nightreign.exe"), result.Exe);
        var journal = OfflineSessionStore.ReadJournal(AppId).Journal!;
        Assert.AreEqual(OfflineSessionState.Running, journal.State);
        Assert.AreEqual(result.Nonce, journal.Nonce);
        Assert.AreEqual($"[shaderless]\r\narmed=offline-eac\r\nsession={result.Nonce}\r\n",
            File.ReadAllText(Path.Combine(_exeDir, "shaderless.armed")));
        Assert.IsTrue(File.Exists(Path.Combine(_exeDir, "d3d12.dll")) && File.Exists(Path.Combine(_exeDir, "shaderless.ini")));
        Assert.IsFalse(File.Exists(Path.Combine(_exeDir, "dxgi.dll")) || File.Exists(Path.Combine(_exeDir, "shaderless.keys")));
        Assert.AreEqual(0, Directory.GetFiles(_exeDir, "*.tmp").Length);
        Assert.IsNull(OfflineSessionStore.ReadRequest(AppId));
        var backup = Directory.GetDirectories(Path.Combine(RecorderManager.GameDir(AppId), "save-backups")).Single();
        Assert.AreEqual("SAVE", File.ReadAllText(Path.Combine(backup, "1", "save.sl2")));
        Assert.AreEqual(OfflineCleanupStatus.Cleaned, Clean().Status);
        AssertUntouched();
    }

    [TestMethod]
    public void Keys_and_the_streamline_companion_go_in_when_needed()
    {
        Write(Path.Combine(_exeDir, "sl.interposer.dll"), "MZ sl");
        _original = OfflineSnapshot.Take(_install);
        Directory.CreateDirectory(RecorderManager.GameDir(AppId));
        using (var f = File.Create(RecorderManager.RecordingPath(AppId))) PsoDb.Write(f, 'B', Enumerable.Repeat((byte)7, 64).ToArray());
        Request();
        Assert.AreEqual(OfflinePrepareStatus.Prepared, Prepare().Status);
        Assert.IsTrue(File.Exists(Path.Combine(_exeDir, "shaderless.keys")) && File.Exists(Path.Combine(_exeDir, "dxgi.dll")));
        Assert.AreEqual(OfflineCleanupStatus.Cleaned, Clean().Status);
        AssertUntouched();
        Assert.AreEqual(0, Directory.GetFiles(OfflineSessionStore.StateDir(AppId), "keys.*").Length);
    }

    [TestMethod]
    public void Five_save_backups_are_kept()
    {
        for (int i = 0; i < 7; i++)
        {
            Request();
            Assert.AreEqual(OfflinePrepareStatus.Prepared, Prepare().Status);
            Assert.AreEqual(OfflineCleanupStatus.Cleaned, Clean().Status);
        }
        Assert.AreEqual(5, Directory.GetDirectories(Path.Combine(RecorderManager.GameDir(AppId), "save-backups")).Length);
    }

    [TestMethod]
    public void Expired_request_is_removed_and_nothing_happens()
    {
        Request(DateTimeOffset.UtcNow.AddSeconds(-121));
        Assert.AreEqual(OfflinePrepareStatus.Expired, Prepare().Status);
        Assert.IsNull(OfflineSessionStore.ReadRequest(AppId));
        AssertUntouched();
    }

    [TestMethod]
    [DataRow("no-request")]
    [DataRow("no-wrapper")]
    [DataRow("catalog")]
    [DataRow("flatpak")]
    [DataRow("not-steam")]
    [DataRow("manifest")]
    [DataRow("no-launcher")]
    [DataRow("other-anticheat")]
    [DataRow("running")]
    [DataRow("compiling")]
    [DataRow("d3d12.dll")]
    [DataRow("DXGI.dll")]
    [DataRow("shaderless.ini")]
    [DataRow("shaderless.db")]
    [DataRow("shaderless.log")]
    [DataRow("shaderless_creates.csv")]
    [DataRow("ReShade.ini")]
    [DataRow("ReShade64.dll")]
    [DataRow("old-recorder")]
    [DataRow("save-copy")]
    public void Refusal_leaves_no_file(string why)
    {
        Request();
        FileStream? compile = null;
        var appId = AppId;
        switch (why)
        {
            case "no-request": OfflineSessionStore.DeleteRequest(AppId); break;
            case "catalog": appId = "123"; break;
            case "flatpak": OfflineSessionStore.WriteRequest(new(AppId, "flatpak_" + AppId, _install, null, "/x", DateTimeOffset.UtcNow)); break;
            case "not-steam": Request(install: Path.Combine(_root, "Games", "Nightreign")); break;
            case "manifest": File.Delete(Path.Combine(_root, "steamapps", $"appmanifest_{AppId}.acf")); break;
            case "no-launcher": File.Delete(Path.Combine(_exeDir, "start_protected_game.exe")); break;
            case "other-anticheat": Directory.CreateDirectory(Path.Combine(_install, "BattlEye")); break;
            case "running": Write(Path.Combine(_proc, "9", "cmdline"), "Z:\\g\\nightreign.exe\0"); break;
            case "compiling": compile = (FileStream)OfflineSessionStore.TryCompileLock(AppId)!; break;
            case "old-recorder": Write(Path.Combine(_native, "d3d12.dll"), "MZ Shaderless_StartWarm"); break;
            case "save-copy":
                Directory.CreateDirectory(RecorderManager.GameDir(AppId));
                Write(Path.Combine(RecorderManager.GameDir(AppId), "save-backups"), "a file where the folder goes");
                break;
            default: Write(Path.Combine(_exeDir, why), "someone's"); break;
        }
        var before = OfflineSnapshot.Take(_install);
        if (why != "no-wrapper") HoldWrapperLock();
        using (compile)
        {
            var result = OfflinePrepare.Run(appId, Options());
            Assert.AreEqual(OfflinePrepareStatus.Failed, result.Status, why);
            Console.WriteLine($"{why}: {string.Join("; ", result.Messages)}");
        }
        CollectionAssert.AreEquivalent(before.ToArray(), OfflineSnapshot.Take(_install).ToArray());
        Assert.IsFalse(OfflineSessionStore.HasJournal(AppId));
    }

    sealed class Killed : Exception;

    /// <summary>Every step of the preparation, with the companion and keys so each file is one.</summary>
    List<string> Steps()
    {
        Write(Path.Combine(_exeDir, "sl.interposer.dll"), "MZ sl");
        _original = OfflineSnapshot.Take(_install);
        Directory.CreateDirectory(RecorderManager.GameDir(AppId));
        using (var f = File.Create(RecorderManager.RecordingPath(AppId))) PsoDb.Write(f, 'B', Enumerable.Repeat((byte)7, 64).ToArray());
        var steps = new List<string>();
        Request();
        var r0 = Prepare(steps.Add); Assert.AreEqual(OfflinePrepareStatus.Prepared, r0.Status, string.Join("; ", r0.Messages));
        Assert.AreEqual(OfflineCleanupStatus.Cleaned, Clean().Status);
        AssertUntouched();
        return steps;
    }

    [TestMethod]
    public void Killed_after_any_step_then_cleaned()
    {
        var steps = Steps();
        CollectionAssert.Contains(steps, "temp:d3d12.dll");
        CollectionAssert.Contains(steps, "file:shaderless.armed");
        foreach (var at in steps)
        {
            Request();
            Assert.ThrowsExactly<Killed>(() => Prepare(s => { if (s == at) throw new Killed(); }, cleanUp: false), at);
            var clean = Clean();
            Assert.IsFalse(clean.Pending, $"{at}: {string.Join("; ", clean.Messages)}");
            AssertUntouched();
            OfflineSessionStore.DeleteRequest(AppId);
        }
    }

    [TestMethod]
    public void Failure_after_any_step_cleans_up_by_itself()
    {
        foreach (var at in Steps())
        {
            Request();
            var result = Prepare(s => { if (s == at) throw new IOException("boom at " + at); });
            Assert.AreEqual(OfflinePrepareStatus.Failed, result.Status, at);
            AssertUntouched();
            Assert.IsNull(OfflineSessionStore.ReadRequest(AppId));
        }
    }

    [TestMethod]
    public void Offline_record_writes_a_request_and_asks_steam()
    {
        var cli = Path.Combine(_root, "shaderless-cli");
        Write(cli, "");
        GameLaunchSpec? asked = null;
        var options = new OfflineRecordOptions
        {
            ProcRoot = _proc, NativeDir = _native, CommandExists = _ => true,
            ProcessStarter = spec => { asked = spec; return (true, null); },
        };
        var result = OfflineRecord.Start(Game(), cli, options);
        Assert.IsTrue(result.Ok, result.Message);
        StringAssert.Contains(asked!.DisplayCommand, $"steam://rungameid/{AppId}");
        var request = OfflineSessionStore.ReadRequest(AppId)!;
        Assert.AreEqual(_install, request.InstallPath);
        Assert.AreEqual(cli, request.CliPath);
        CollectionAssert.AreEquivalent(_original.ToArray(), OfflineSnapshot.Take(_install).ToArray());
        Assert.AreEqual(cli + "\n", File.ReadAllText(Path.Combine(_data, "bin", "cli-path")));
        Assert.IsTrue(File.GetUnixFileMode(OfflineWrapper.ScriptPath).HasFlag(UnixFileMode.UserExecute));
        Assert.IsFalse(OfflineWrapper.Script().Contains("@APPIDS@"));

        // a waiting request blocks Play, Record and Compile, not Import
        Assert.IsNull(OfflineSessionGuard.BlockReason(Game()));
        Assert.IsNotNull(OfflineSessionGuard.LaunchBlockReason(Game()));
        Assert.IsFalse(GameLauncher.Launch(Game(), procRoot: _proc, processStarter: _ => (true, null)).Ok);
        Assert.IsFalse(RecorderManager.TryAutoInstall(Game()));
        Assert.ThrowsExactly<InvalidOperationException>(() => RecorderManager.Install(Game()));
        Assert.AreEqual("waiting", OfflineStatus.Read(cli).Single().Kind);

        // expired: reported once, then gone, and it blocks nothing
        Request(DateTimeOffset.UtcNow.AddMinutes(-3));
        Assert.IsNull(OfflineSessionGuard.LaunchBlockReason(Game()));
        Assert.AreEqual("expired", OfflineStatus.Read(cli).Single().Kind);
        Assert.AreEqual(0, OfflineStatus.Read(cli).Count);

        // steam that can't be asked leaves no request
        Assert.IsFalse(OfflineRecord.Start(Game(), cli, options with { ProcessStarter = _ => (false, "no steam") }).Ok);
        Assert.IsNull(OfflineSessionStore.ReadRequest(AppId));
    }

    /// <summary>LOTF's layout: the launcher and EasyAntiCheat at the root, the exe four folders down.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Lords_of_the_Fallen_layout(bool eac)
    {
        const string lotf = "1501750";
        var install = Path.Combine(_root, "steamapps", "common", "Lords of the Fallen");
        var exe = Path.Combine(install, "LOTF2", "Binaries", "Win64", "LOTF2-Win64-Shipping.exe");
        Write(exe, "MZ game");
        Write(Path.Combine(install, "LOTF2.exe"), "MZ stub");
        if (eac) Write(Path.Combine(install, "EasyAntiCheat", "settings.json"), "{}");
        Write(Path.Combine(_root, "steamapps", $"appmanifest_{lotf}.acf"), "\"installdir\" \"Lords of the Fallen\"");
        var before = OfflineSnapshot.Take(install);
        OfflineSessionStore.WriteRequest(new(lotf, lotf, install, null, "/x", DateTimeOffset.UtcNow));
        using var wrapper = new FileStream(OfflineSessionStore.WrapperLockPath(lotf), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var result = OfflinePrepare.Run(lotf, Options());
        if (eac)
        {
            Assert.AreEqual(OfflinePrepareStatus.Prepared, result.Status, string.Join("; ", result.Messages));
            Assert.AreEqual(Path.Combine(install, "LOTF2.exe"), result.Launcher);
            Assert.IsTrue(File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, "d3d12.dll")));
            var cleanup = OfflineCleanup.Clean(lotf, new() { ProcRoot = _proc, Wait = TimeSpan.Zero, FromWrapper = true });
            Assert.AreEqual(OfflineCleanupStatus.Cleaned, cleanup.Status);
        }
        else
        {
            Assert.AreEqual(OfflinePrepareStatus.Failed, result.Status);
            StringAssert.Contains(string.Join("; ", result.Messages), "expected EasyAntiCheat");
        }
        CollectionAssert.AreEquivalent(before.ToArray(), OfflineSnapshot.Take(install).ToArray());
    }

    [TestMethod]
    public void Record_and_auto_record_still_refuse_anti_cheat()
    {
        Assert.ThrowsExactly<InvalidOperationException>(() => RecorderManager.Install(Game()));
        Assert.IsFalse(RecorderManager.TryAutoInstall(Game()));
        AssertUntouched();
    }

    [TestMethod]
    public void Pending_session_is_reported_with_its_command()
    {
        Request();
        Assert.AreEqual(OfflinePrepareStatus.Prepared, Prepare().Status);
        var options = new OfflineCleanupOptions { ProcRoot = _proc, Wait = TimeSpan.Zero, LockWait = TimeSpan.Zero };
        var active = OfflineStatus.Read("/c/shaderless-cli", options).Single();
        Assert.AreEqual("active", active.Kind);
        _wrapperLock!.Dispose();
        _wrapperLock = null;
        Write(Path.Combine(_exeDir, "new.dll"), "x");
        var pending = OfflineStatus.Read("/c/shaderless-cli", options).Single();
        Assert.AreEqual("pending", pending.Kind);
        Assert.AreEqual($"\"/c/shaderless-cli\" offline-recover {AppId}", pending.Command);
    }
}
