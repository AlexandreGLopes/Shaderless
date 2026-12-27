using System.Security.Cryptography;
using Shaderless.Core.Drivers;
using Shaderless.Core.Games;
using Shaderless.Core.Models;

namespace Shaderless.Tests;

/// <summary>Section 6.8, item 1 of docs/offline-eac-session.md: a reset of an NVIDIA cache moves files to a backup, never deletes.</summary>
[TestClass]
public class NvidiaBackupTests
{
    const string AppId = "2622380";

    string _root = null!, _data = null!, _cache = null!, _leaf = null!, _vkd3d = null!, _gl = null!, _work = null!, _exeDir = null!;

    [TestInitialize]
    public void Init()
    {
        _root = Directory.CreateTempSubdirectory("shaderless-nvbackup-").FullName;
        _data = Path.Combine(_root, "data");
        Directory.CreateDirectory(_data);
        Shaderless.Core.AppPaths.TestDataDirOverride = _data;
        _cache = Path.Combine(_root, "library", "steamapps", "shadercache", AppId);
        _vkd3d = Path.Combine(_cache, "VKD3D_shader_cache");
        _gl = Path.Combine(_cache, "nvidiav1", "GLCache");
        _leaf = Path.Combine(_gl, "ee579c6f", "ca212eac");
        _work = Path.Combine(_root, "work");
        _exeDir = Path.Combine(_root, "game", "Binaries", "Win64");
        foreach (var d in new[] { _vkd3d, _leaf, _work, _exeDir }) Directory.CreateDirectory(d);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Shaderless.Core.AppPaths.TestDataDirOverride = null;
        Directory.Delete(_root, true);
    }

    static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    /// <summary>The game's files, as they are after the game ran: Steam's cache, the game's own, a vkd3d cache and one in the exe folder.</summary>
    Dictionary<string, string> Populate()
    {
        var files = new Dictionary<string, byte[]>
        {
            [Path.Combine(_leaf, "steam_shader_cache.bin")] = [1, 2, 3],
            [Path.Combine(_leaf, "steam_shader_cache.toc")] = [4, 5],
            [Path.Combine(_leaf, "steamapp_merged_shader_cache.bin")] = new byte[2048],
            [Path.Combine(_leaf, "steamapp_merged_shader_cache.toc")] = [9, 9, 9],
            [Path.Combine(_leaf, "steamapp_shader_cache.bin")] = [7, 7],
            [Path.Combine(_leaf, "shaderless_part1.bin")] = [8, 8, 8],
            [Path.Combine(_vkd3d, "vkd3d-proton.Game.exe.cache")] = [6, 6],
            [Path.Combine(_exeDir, "vkd3d-proton.cache")] = [5, 5, 5],
            [Path.Combine(_cache, "DXVK_state_cache", "Game.dxvk-cache")] = [3, 3],
        };
        foreach (var (path, bytes) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }
        return files.Keys.ToDictionary(p => p, Sha);
    }

    string? Prepare(string? key, string proton = "/proton-a/proton") =>
        ProtonRunner.PrepareDriverCachesForWarmer(_cache, _vkd3d, _gl, proton, _work, isIncrementalRun: false, _exeDir, backupKey: key);

    string[] BackupDirs => Directory.Exists(CompiledCache.BackupRoot(AppId)) ? Directory.GetDirectories(CompiledCache.BackupRoot(AppId)) : [];

    static string[] FilesUnder(string dir) => Directory.GetFiles(dir, "*", SearchOption.AllDirectories);

    [TestMethod]
    public void Reset_MovesTheFilesToABackup_InsteadOfDeletingThem()
    {
        var before = Populate();
        Assert.IsNull(Prepare(AppId));   // first compile: no stamp, so it counts as a runtime change

        foreach (var path in before.Keys.Where(p => !p.Contains("DXVK_state_cache"))) Assert.IsFalse(File.Exists(path), path);
        var backup = BackupDirs.Single();
        var stored = FilesUnder(Path.Combine(backup, "files")).Select(Sha).Order().ToList();
        CollectionAssert.AreEqual(before.Values.Order().ToList(), stored);
        Assert.IsTrue(File.Exists(Path.Combine(backup, "files", "nvidiav1", "GLCache", "ee579c6f", "ca212eac", "steam_shader_cache.bin")));
        Assert.IsTrue(File.Exists(Path.Combine(backup, "manifest.json")));
        StringAssert.Contains(File.ReadAllText(Path.Combine(backup, "manifest.json")), "\"applied\"");
        Assert.IsTrue(File.Exists(Path.Combine(_cache, "shaderless_runtime.stamp")));
    }

    [TestMethod]
    public void WithoutAKey_TheResetStillDeletes_AsBefore()
    {
        var before = Populate();
        Assert.IsNull(Prepare(null));
        foreach (var path in before.Keys.Where(p => !p.Contains("DXVK_state_cache"))) Assert.IsFalse(File.Exists(path), path);
        Assert.AreEqual(0, BackupDirs.Length);
    }

    [TestMethod]
    public void NoReset_NoBackup()
    {
        Assert.IsNull(Prepare(AppId));   // writes the stamp
        var before = Populate();
        Assert.IsNull(ProtonRunner.PrepareDriverCachesForWarmer(_cache, _vkd3d, _gl, "/proton-a/proton", _work, isIncrementalRun: true, _exeDir,
            backupKey: AppId));
        Assert.AreEqual(0, BackupDirs.Length);
        Assert.IsTrue(File.Exists(Path.Combine(_vkd3d, "vkd3d-proton.Game.exe.cache")));
    }

    [TestMethod]
    public void NotEnoughSpace_RemovesNothing_AndLeavesNoStamp()
    {
        var before = Populate();
        string? error = CompiledCache.MoveToBackup(AppId, _cache, before.Keys, freeSpace: _ => 1024);
        StringAssert.Contains(error, "Not enough free disk space");
        foreach (var (path, hash) in before) Assert.AreEqual(hash, Sha(path));
        Assert.AreEqual(0, BackupDirs.Length);
    }

    [TestMethod]
    public void OnlyTheLastTwoBackupsAreKept()
    {
        for (int i = 0; i < 3; i++)
        {
            Populate();
            Assert.IsNull(Prepare(AppId));
            Thread.Sleep(5);
        }
        Assert.AreEqual(2, BackupDirs.Length);
    }

    GameInfo Game() => new(AppId, "Test Game", GameSource.Steam, Path.Combine(_root, "library", "steamapps", "common", "Test Game"),
        Path.Combine(_root, "library", "steamapps", "common", "Test Game", "game.exe"), null, null, GameEngine.Unknown,
        CacheState.NeedsCompilation, 100, 0, null);

    CacheApplyOptions Options() => new() { ProcRoot = Directory.CreateDirectory(Path.Combine(_root, "proc")).FullName, Yes = true };

    [TestMethod]
    public void Undo_PutsEverythingBack_IncludingAFileOutsideTheCacheFolder()
    {
        var before = Populate();
        Assert.IsNull(Prepare(AppId));
        var result = CompiledCache.Undo(Game(), Options());
        Assert.AreEqual(CacheApplyStatus.Done, result.Status, result.Message);
        foreach (var (path, hash) in before) Assert.AreEqual(hash, Sha(path), path);
        Assert.AreEqual(0, BackupDirs.Length);
    }

    [DataTestMethod]
    [DataRow("manifest", false)]
    [DataRow("journal", false)]
    [DataRow("moved:steamapp_shader_cache.bin", false)]
    [DataRow("moved:vkd3d-proton.cache", false)]
    [DataRow("moved:Game.dxvk-cache", true)]   // the last file: everything is in the backup already
    public void InterruptedBackup_IsFinishedOrUndoneByRecover(string stopAt, bool allMoved)
    {
        var before = Populate();
        Assert.ThrowsExactly<Crash>(() => CompiledCache.MoveToBackup(AppId, _cache, before.Keys.ToList(),
            checkpoint: step => { if (step == stopAt) throw new Crash(); }));

        Assert.IsNull(CompiledCache.Recover(Game(), Options()), stopAt);
        if (allMoved)
        {
            foreach (var path in before.Keys) Assert.IsFalse(File.Exists(path), path);
            Assert.AreEqual(before.Count, FilesUnder(Path.Combine(BackupDirs.Single(), "files")).Length);
        }
        else
        {
            foreach (var (path, hash) in before) Assert.AreEqual(hash, Sha(path), path);
            Assert.AreEqual(0, BackupDirs.Length);
        }
    }

    sealed class Crash : Exception;
}
