using System.Diagnostics;
using Shaderless.Core.Games;

namespace Shaderless.Tests;

/// <summary>Section 5.9: wrapper.lock in the cleanup and offline-recover.</summary>
[TestClass]
public class OfflinePhase3RecoverTests
{
    const string AppId = "2622380";
    const string Nonce = "0123456789abcdef0123456789abcdef";

    string _root = null!, _install = null!, _exeDir = null!, _proc = null!;
    IReadOnlyList<OfflineFileEntry> _original = null!;

    [TestInitialize]
    public void Init()
    {
        _root = Directory.CreateTempSubdirectory("shaderless-rec-").FullName;
        Directory.CreateDirectory(Path.Combine(_root, "data"));
        Shaderless.Core.AppPaths.TestDataDirOverride = Path.Combine(_root, "data");
        _install = Path.Combine(_root, "steamapps", "common", "ELDEN RING NIGHTREIGN");
        _exeDir = Path.Combine(_install, "Game");
        _proc = Path.Combine(_root, "proc");
        Write(Path.Combine(_exeDir, "nightreign.exe"), "MZ game");
        Write(Path.Combine(_exeDir, "start_protected_game.exe"), "MZ eac");
        Write(Path.Combine(_root, "steamapps", $"appmanifest_{AppId}.acf"), "\"buildid\" \"1\"");
        Write(Path.Combine(_proc, "1", "cmdline"), "/sbin/init\0");
        _original = OfflineSnapshot.Take(_install);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Shaderless.Core.AppPaths.TestDataDirOverride = null;
        Directory.Delete(_root, true);
    }

    static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    string In(string name) => Path.Combine(_exeDir, name);

    void Start(params (string Name, string Content)[] files)
    {
        OfflineSessionStore.WriteJournal(AppId, new OfflineJournal
        {
            State = OfflineSessionState.Running, Nonce = Nonce, InstallPath = _install, ExeDir = _exeDir, BuildId = "1",
            Original = _original, Created = ["d3d12.dll", "shaderless.ini", "shaderless.log"], Hashes = new Dictionary<string, string>(),
        });
        foreach (var (name, content) in files) Write(In(name), content);
    }

    OfflineRecoverOptions Options(string? install = null) => new()
    {
        Cleanup = new() { ProcRoot = _proc, Wait = TimeSpan.Zero, LockWait = TimeSpan.Zero },
        FindInstall = _ => install ?? _install,
    };

    OfflineRecoverResult Recover(bool yes) => OfflineCleanup.Recover(AppId, yes, Options());
    string Tree() => string.Join("|", OfflineSnapshot.Take(_install).Select(f => f.Path + ":" + f.Size).Order());

    void AssertPreviewChangesNothing()
    {
        string before = Tree();
        var result = Recover(false);
        Assert.IsFalse(result.Ended);
        Assert.AreEqual(before, Tree());
        Assert.IsTrue(OfflineSessionStore.HasJournal(AppId));
    }

    [TestMethod]
    public void No_session()
    {
        Assert.IsTrue(Recover(false).Ended);
        Assert.IsTrue(Recover(true).Ended);
    }

    [TestMethod]
    public void Changed_program_file_is_accepted_only_with_yes()
    {
        Start(("shaderless.ini", "x"));
        Write(In("other.dll"), "new program");
        AssertPreviewChangesNothing();
        Assert.IsTrue(Recover(false).Messages.Any(m => m.Contains("other.dll")));
        var result = Recover(true);
        Assert.IsTrue(result.Ended, string.Join("; ", result.Messages));
        Assert.IsTrue(File.Exists(In("other.dll")));
        Assert.IsFalse(File.Exists(In("shaderless.ini")));
        Assert.IsFalse(OfflineSessionStore.HasJournal(AppId));
    }

    [TestMethod]
    public void Third_party_dll_stays_and_the_session_ends()
    {
        Start(("d3d12.dll", "MZ some mod"), ("shaderless.ini", "x"));
        AssertPreviewChangesNothing();
        Assert.IsTrue(Recover(true).Ended);
        Assert.AreEqual("MZ some mod", File.ReadAllText(In("d3d12.dll")));
        Assert.IsFalse(File.Exists(In("shaderless.ini")));
    }

    [TestMethod]
    public void Our_dll_is_removed()
    {
        Start(("d3d12.dll", "MZ Shaderless_StartWarm"));
        Assert.IsTrue(Recover(true).Ended);
        Assert.IsFalse(File.Exists(In("d3d12.dll")));
    }

    [TestMethod]
    public void A_listed_folder_keeps_the_session()
    {
        Start();
        Directory.CreateDirectory(In("shaderless.ini"));
        Assert.IsFalse(Recover(true).Ended);
        Assert.IsTrue(OfflineSessionStore.HasJournal(AppId));
    }

    [TestMethod]
    public void Running_game_or_wrapper_stops_the_recovery()
    {
        Start(("shaderless.ini", "x"));
        Write(Path.Combine(_proc, "7", "cmdline"), "Z:\\x\\nightreign.exe\0");
        Assert.IsFalse(Recover(true).Ended);
        Assert.IsTrue(File.Exists(In("shaderless.ini")));
        Directory.Delete(Path.Combine(_proc, "7"), true);
        using (new FileStream(OfflineSessionStore.WrapperLockPath(AppId), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            Assert.IsFalse(Recover(true).Ended);
        Assert.IsTrue(File.Exists(In("shaderless.ini")));
        Assert.IsTrue(Recover(true).Ended);
    }

    [TestMethod]
    public void Cleanup_honours_the_wrapper_lock_unless_it_comes_from_the_wrapper()
    {
        Start(("shaderless.ini", "x"));
        var options = new OfflineCleanupOptions { ProcRoot = _proc, Wait = TimeSpan.Zero, LockWait = TimeSpan.Zero };
        // held by a real flock(1), as the wrapper does
        var psi = new ProcessStartInfo("flock") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true };
        foreach (var a in new[] { OfflineSessionStore.WrapperLockPath(AppId), "sh", "-c", "echo held; read x" }) psi.ArgumentList.Add(a);
        using var holder = Process.Start(psi)!;
        Assert.AreEqual("held", holder.StandardOutput.ReadLine());
        Assert.AreEqual(OfflineCleanupStatus.GameActive, OfflineCleanup.Clean(AppId, options).Status);
        Assert.IsTrue(File.Exists(In("shaderless.ini")));
        Assert.AreEqual(OfflineCleanupStatus.Cleaned, OfflineCleanup.Clean(AppId, options with { FromWrapper = true }).Status);
        holder.StandardInput.WriteLine();
        holder.WaitForExit();
    }

    [TestMethod]
    public void Uninstalled_game()
    {
        Start();
        Directory.Delete(_install, true);
        // the appmanifest is still there: not uninstalled
        Assert.IsFalse(Recover(true).Ended);
        File.Delete(Path.Combine(_root, "steamapps", $"appmanifest_{AppId}.acf"));
        Assert.IsFalse(Recover(false).Ended);
        Assert.IsTrue(OfflineSessionStore.HasJournal(AppId));
        Assert.IsTrue(Recover(true).Ended);
        Assert.IsFalse(OfflineSessionStore.HasJournal(AppId));
    }

    [TestMethod]
    public void Missing_disk_is_not_an_uninstall()
    {
        Start();
        Directory.Delete(Path.Combine(_root, "steamapps"), true);
        Assert.IsFalse(Recover(true).Ended);
        Assert.IsTrue(OfflineSessionStore.HasJournal(AppId));
    }

    [TestMethod]
    public void Corrupt_journal_removes_only_what_is_ours_by_itself()
    {
        Start(("shaderless.ini", "x"), ("shaderless.armed", "x"), ("shaderless.db", ""), ("shaderless.log", "log"),
            ("shaderless.keys", "k"), ("shaderless_creates.csv", "a"), ($"d3d12.dll.{Nonce}.tmp", "t"),
            ("d3d12.dll", "MZ Shaderless_StartWarm"), ("dxgi.dll", "MZ some mod"), ("other.tmp", "keep"));
        File.WriteAllText(OfflineSessionStore.JournalPath(AppId), "{ broken");
        AssertPreviewChangesNothing();
        var result = Recover(true);
        Assert.IsTrue(result.Ended, string.Join("; ", result.Messages));
        CollectionAssert.AreEquivalent(new[] { "nightreign.exe", "start_protected_game.exe", "dxgi.dll", "other.tmp" },
            Directory.GetFiles(_exeDir).Select(Path.GetFileName).ToArray());
        var kept = Directory.GetFiles(OfflineSessionStore.SessionFilesDir(AppId)).Select(Path.GetFileName).ToList();
        Assert.IsTrue(kept.Any(f => f!.StartsWith("session-corrupt-")) && kept.Any(f => f!.EndsWith(".log")));
    }

    [TestMethod]
    public void Corrupt_journal_without_the_install_stays()
    {
        Start(("shaderless.ini", "x"));
        File.WriteAllText(OfflineSessionStore.JournalPath(AppId), "{ broken");
        Assert.IsFalse(OfflineCleanup.Recover(AppId, true, Options(Path.Combine(_root, "nowhere"))).Ended);
        Assert.IsTrue(OfflineSessionStore.HasJournal(AppId));
        Assert.IsTrue(File.Exists(In("shaderless.ini")));
    }
}
