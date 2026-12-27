using System.Security.Cryptography;
using System.Text;
using Shaderless.Core.Drivers;
using Shaderless.Core.Games;
using Shaderless.Core.Models;

namespace Shaderless.Tests;

/// <summary>Section 6.2 of docs/offline-eac-session.md, with synthetic Fossilize databases in temporary folders.</summary>
[TestClass]
public class CacheApplyTests
{
    const string AppId = "1234567";
    const string Gpu = "mesa_shader_cache_sf/e7ba452f/AMD RADV TEST", Gpu2 = "mesa_shader_cache_sf/43c45793/AMD RADV TEST";

    string _root = null!, _data = null!, _proc = null!;
    GameInfo _game = null!;

    [TestInitialize]
    public void Init()
    {
        _root = Directory.CreateTempSubdirectory("shaderless-cache-").FullName;
        _data = Path.Combine(_root, "data");
        _proc = Path.Combine(_root, "proc");
        Directory.CreateDirectory(_data);
        Directory.CreateDirectory(_proc);
        Shaderless.Core.AppPaths.TestDataDirOverride = _data;
        string install = Path.Combine(_root, "library", "steamapps", "common", "Test Game");
        Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(install, "game.exe"), "MZ");
        _game = Game(AppId, install);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Shaderless.Core.AppPaths.TestDataDirOverride = null;
        Directory.Delete(_root, true);
    }

    static GameInfo Game(string id, string install) => new(id, "Test Game", GameSource.Steam, install, Path.Combine(install, "game.exe"),
        null, null, GameEngine.Unknown, CacheState.NeedsCompilation, 100, 0, null);

    string Cache => Path.Combine(_root, "library", "steamapps", "shadercache", AppId);
    string Compiled => CompiledCache.PathFor(AppId);

    CacheApplyOptions Options(bool yes = false, Action<string>? checkpoint = null) =>
        new() { ProcRoot = _proc, Yes = yes, Checkpoint = checkpoint };

    // ---- synthetic databases, written independently of FozDb ----

    static readonly byte[] Magic = [0x81, .. "FOSSILIZEDB"u8, 0, 0, 0, 6];

    static uint Crc(byte[] bytes)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }
        return crc;
    }

    static string Name(int i) => Convert.ToHexString(SHA1.HashData(BitConverter.GetBytes(i))).ToLowerInvariant();

    internal static void WriteDb(string dir, params int[] ids)
    {
        Directory.CreateDirectory(dir);
        using var data = new MemoryStream();
        using var index = new MemoryStream();
        data.Write(Magic);
        index.Write(Magic);
        foreach (int id in ids)
        {
            var name = Encoding.ASCII.GetBytes(Name(id));
            var payload = Encoding.ASCII.GetBytes($"shader number {id} {new string('x', id % 7)}");
            data.Write(name);
            long offset = data.Position;
            foreach (var v in new[] { (uint)payload.Length, 1u, Crc(payload), (uint)payload.Length }) data.Write(BitConverter.GetBytes(v));
            data.Write(payload);
            index.Write(name);
            foreach (var v in new[] { 8u, 1u, 0u, 8u }) index.Write(BitConverter.GetBytes(v));
            index.Write(BitConverter.GetBytes(offset));
        }
        File.WriteAllBytes(Path.Combine(dir, "foz_cache.foz"), data.ToArray());
        File.WriteAllBytes(Path.Combine(dir, "foz_cache_idx.foz"), index.ToArray());
    }

    static HashSet<string> Names(string dir) => FozDb.Read(dir, verifyPayloads: true)
        .Select(r => Encoding.ASCII.GetString(File.ReadAllBytes(Path.Combine(dir, "foz_cache.foz")).AsSpan((int)r.Offset - 40, 40)))
        .ToHashSet();

    static HashSet<string> Expected(params int[] ids) => ids.Select(Name).ToHashSet();

    /// <summary>Every file under the game's cache, with its hash.</summary>
    Dictionary<string, string> Snapshot() => !Directory.Exists(Cache) ? [] :
        Directory.GetFiles(Cache, "*", SearchOption.AllDirectories).ToDictionary(
            f => Path.GetRelativePath(Cache, f), f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));

    void AssertCache(Dictionary<string, string> expected) =>
        CollectionAssert.AreEqual(expected.OrderBy(p => p.Key).ToList(), Snapshot().OrderBy(p => p.Key).ToList());

    /// <summary>Game: two driver folders and an untouched one. Compiled: more for the first two, and an empty database.</summary>
    void Arrange()
    {
        WriteDb(Path.Combine(Cache, Gpu), 1, 2, 3);
        WriteDb(Path.Combine(Cache, Gpu2), 10);
        WriteDb(Path.Combine(Cache, "mesa_shader_cache_sf", "other", "gpu"), 50);
        File.WriteAllText(Path.Combine(Cache, Gpu, "index"), "mesa's own");
        WriteDb(Path.Combine(Compiled, Gpu), 2, 3, 4, 5);
        WriteDb(Path.Combine(Compiled, Gpu2), 10, 11);
        WriteDb(Path.Combine(Compiled, "mesa_shader_cache_sf", "empty", "gpu"));
    }

    int Backups() => Directory.Exists(CompiledCache.BackupRoot(AppId)) ? Directory.GetDirectories(CompiledCache.BackupRoot(AppId)).Length : 0;

    // ---- paths ----

    [TestMethod]
    public void SteamPaths_FollowTheLibraryOfTheGame_AndAFolderWithOnlyShadercacheIsNoRoot()
    {
        Assert.AreEqual(Cache, ProtonRunner.GetSteamShaderCachePath(AppId, _game.InstallPath));

        string home = Path.Combine(_root, "home"), xdg = Path.Combine(home, ".local", "share");
        string stray = Path.Combine(xdg, "Steam"), real = Path.Combine(home, ".steam", "steam"), library = Path.Combine(_root, "library");
        Directory.CreateDirectory(Path.Combine(stray, "steamapps", "shadercache", AppId));
        Directory.CreateDirectory(Path.Combine(real, "steamapps", "shadercache"));
        File.WriteAllText(Path.Combine(real, "steamapps", "libraryfolders.vdf"), $"\"libraryfolders\"\n{{\n \"1\"\n {{\n  \"path\"  \"{library}\"\n }}\n}}");
        File.WriteAllText(Path.Combine(library, "steamapps", $"appmanifest_{AppId}.acf"), "");
        Directory.CreateDirectory(Path.Combine(library, "steamapps", "shadercache"));

        CollectionAssert.AreEqual(new[] { real }, ProtonRunner.GetAllSteamRoots(home, xdg).ToArray());
        Assert.AreEqual(Cache, ProtonRunner.GetSteamShaderCachePath(AppId, homeDir: home, xdgDataHome: xdg), "found by the appmanifest");
        CollectionAssert.AreEquivalent(
            new[] { Path.Combine(real, "steamapps", "shadercache"), Path.Combine(library, "steamapps", "shadercache") },
            ProtonRunner.GetAllSteamShaderCacheRoots(home, xdg).ToArray());
    }

    [TestMethod]
    public void Scope_IsNativeSteamOnMesaOrNvidia()
    {
        Assert.IsTrue(CompiledCache.Applies(_game, mesa: true));
        Assert.IsTrue(CompiledCache.Applies(_game, new MesaBackend()));
        Assert.IsTrue(CompiledCache.Applies(_game, new NvidiaBackend()));
        Assert.IsFalse(CompiledCache.Applies(_game, mesa: false), "no driver with a separate cache");
        Assert.IsFalse(CompiledCache.Applies(_game, null));
        foreach (var other in new[] { _game with { Id = "flatpak_1234567", IsFlatpak = true }, _game with { Source = GameSource.Heroic },
                     _game with { Source = GameSource.Lutris } })
        {
            Assert.IsFalse(CompiledCache.Applies(other, mesa: true), other.Id);
            Assert.IsFalse(CompiledCache.Applies(other, mesa: false, nvidia: true), other.Id);
        }
    }

    // ---- compare, add, replace ----

    [TestMethod]
    public void Compare_CountsOverTheCompiledDriverFolders()
    {
        Arrange();
        var before = Snapshot();
        var c = CompiledCache.Compare(Compiled, Cache);
        Assert.AreEqual(new CacheComparison(3, 3, 1), c);
        var info = CompiledCache.Summarize(_game);
        Assert.AreEqual(3, info.New);
        Assert.IsFalse(info.HasBackup);
        AssertCache(before);
    }

    [TestMethod]
    public void Add_AppendsOnlyWhatIsMissing_AndASecondAddDoesNothing()
    {
        Arrange();
        var original = File.ReadAllBytes(Path.Combine(Cache, Gpu, "foz_cache.foz"));
        var untouched = Snapshot().Where(p => p.Key.Contains("other") || p.Key.EndsWith("/index")).ToList();
        var compiled = File.ReadAllBytes(Path.Combine(Compiled, Gpu, "foz_cache.foz"));

        Assert.AreEqual(CacheApplyStatus.Done, CompiledCache.Add(_game, Options()).Status);

        CollectionAssert.AreEquivalent(Expected(1, 2, 3, 4, 5).ToList(), Names(Path.Combine(Cache, Gpu)).ToList());
        CollectionAssert.AreEquivalent(Expected(10, 11).ToList(), Names(Path.Combine(Cache, Gpu2)).ToList());
        CollectionAssert.AreEqual(original, File.ReadAllBytes(Path.Combine(Cache, Gpu, "foz_cache.foz"))[..original.Length]);
        CollectionAssert.AreEqual(compiled, File.ReadAllBytes(Path.Combine(Compiled, Gpu, "foz_cache.foz")));
        foreach (var file in untouched) Assert.AreEqual(file.Value, Snapshot()[file.Key]);
        Assert.IsFalse(Directory.Exists(Path.Combine(Cache, "mesa_shader_cache_sf", "empty")));
        Assert.IsEmpty(Directory.GetFiles(Cache, "*.shaderless-tmp", SearchOption.AllDirectories));

        var after = Snapshot();
        var again = CompiledCache.Add(_game, Options());
        Assert.AreEqual(CacheApplyStatus.Nothing, again.Status);
        StringAssert.Contains(again.Message, "Nothing new");
        AssertCache(after);
        Assert.AreEqual(1, Backups());
        Assert.AreEqual(0, CompiledCache.Summarize(_game).New);
        Assert.IsTrue(CompiledCache.Summarize(_game).HasBackup);
    }

    [TestMethod]
    public void Add_CreatesAMissingDriverFolder_AndUndoRemovesIt()
    {
        WriteDb(Path.Combine(Compiled, Gpu), 1, 2);
        Assert.AreEqual(CacheApplyStatus.Done, CompiledCache.Add(_game, Options()).Status);
        CollectionAssert.AreEquivalent(Expected(1, 2).ToList(), Names(Path.Combine(Cache, Gpu)).ToList());
        Assert.AreEqual(CacheApplyStatus.Done, CompiledCache.Undo(_game, Options()).Status);
        Assert.IsEmpty(Snapshot());
    }

    [TestMethod]
    public void Replace_AsksWithTheCountLost_ThenSwapsOnlyTheCompiledFolders()
    {
        Arrange();
        var before = Snapshot();
        var ask = CompiledCache.Replace(_game, Options());
        Assert.AreEqual(CacheApplyStatus.NeedsConfirmation, ask.Status);
        StringAssert.Contains(ask.Message, "lose 1 shaders");
        AssertCache(before);

        Assert.AreEqual(CacheApplyStatus.Done, CompiledCache.Replace(_game, Options(yes: true)).Status);
        CollectionAssert.AreEquivalent(Expected(2, 3, 4, 5).ToList(), Names(Path.Combine(Cache, Gpu)).ToList());
        CollectionAssert.AreEquivalent(Expected(50).ToList(), Names(Path.Combine(Cache, "mesa_shader_cache_sf", "other", "gpu")).ToList());

        Assert.AreEqual(CacheApplyStatus.Done, CompiledCache.Undo(_game, Options()).Status);
        AssertCache(before);
        Assert.AreEqual(CacheApplyStatus.Nothing, CompiledCache.Undo(_game, Options()).Status);
    }

    [TestMethod]
    public void Undo_RefusesWithoutYes_WhenTheCacheChangedSince()
    {
        Arrange();
        var before = Snapshot();
        CompiledCache.Add(_game, Options());
        WriteDb(Path.Combine(Cache, Gpu), 1, 2, 3, 4, 5, 6);
        var changed = Snapshot();
        Assert.AreEqual(CacheApplyStatus.NeedsConfirmation, CompiledCache.Undo(_game, Options()).Status);
        AssertCache(changed);
        Assert.AreEqual(CacheApplyStatus.Done, CompiledCache.Undo(_game, Options(yes: true)).Status);
        AssertCache(before);
    }

    [TestMethod]
    public void Backups_OnlyTheLastTwoAreKept()
    {
        Arrange();
        CompiledCache.Add(_game, Options());
        for (int i = 100; i < 103; i++)
        {
            WriteDb(Path.Combine(Compiled, Gpu), i);
            Assert.AreEqual(CacheApplyStatus.Done, CompiledCache.Add(_game, Options()).Status);
        }
        Assert.AreEqual(2, Backups());
    }

    /// <summary>Folders Shaderless didn't make (a copy kept by hand, notes) survive recovery and trimming; a manifest-less
    /// folder with Shaderless's own name is still an interrupted backup and goes.</summary>
    [TestMethod]
    public void Backups_FoldersShaderlessDidntMake_AreNeverTouched()
    {
        Arrange();
        string root = CompiledCache.BackupRoot(AppId);
        string manual = Path.Combine(root, "phase0-2026-12-27-compiled"), notes = Path.Combine(root, "notes");
        string interrupted = Path.Combine(root, "20260101-000000-0000000");
        foreach (var dir in new[] { manual, notes, interrupted }) Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(manual, "kept.bin"), "data");
        File.WriteAllText(Path.Combine(notes, "manifest.json"), "{ not ours");

        Assert.IsNull(CompiledCache.Recover(_game, Options()));
        Assert.IsTrue(File.Exists(Path.Combine(manual, "kept.bin")));
        Assert.IsTrue(File.Exists(Path.Combine(notes, "manifest.json")));
        Assert.IsFalse(Directory.Exists(interrupted), "an interrupted backup of Shaderless's own is still cleaned");

        CompiledCache.Add(_game, Options());
        for (int i = 100; i < 103; i++)
        {
            WriteDb(Path.Combine(Compiled, Gpu), i);
            Assert.AreEqual(CacheApplyStatus.Done, CompiledCache.Add(_game, Options()).Status);
        }
        Assert.IsTrue(File.Exists(Path.Combine(manual, "kept.bin")));
        Assert.IsTrue(Directory.Exists(notes));
        Assert.AreEqual(4, Backups(), "two of Shaderless's backups plus the two other folders");
    }

    [TestMethod]
    public void Add_AboveTheThreshold_AsksFirst()
    {
        Arrange();
        var before = Snapshot();
        var ask = CompiledCache.Add(_game, Options() with { LargeAddThreshold = 2 });
        Assert.AreEqual(CacheApplyStatus.NeedsConfirmation, ask.Status);
        StringAssert.Contains(ask.Message, "slow down");
        AssertCache(before);
        Assert.AreEqual(200_000, new CacheApplyOptions().LargeAddThreshold);
        Assert.AreEqual(CacheApplyStatus.Done, CompiledCache.Add(_game, Options(yes: true) with { LargeAddThreshold = 2 }).Status);
    }

    [TestMethod]
    public void From_AcceptsOnlyAShaderlessCompile()
    {
        Arrange();
        string old = Path.Combine(_root, "old");
        WriteDb(Path.Combine(old, Gpu), 77);
        Assert.AreEqual(CacheApplyStatus.Refused, CompiledCache.Add(_game, Options() with { From = old }).Status);
        File.WriteAllText(Path.Combine(old, "shaderless_runtime.stamp"), "x");
        Assert.AreEqual(CacheApplyStatus.Done, CompiledCache.Add(_game, Options() with { From = old }).Status);
        CollectionAssert.AreEquivalent(Expected(1, 2, 3, 77).ToList(), Names(Path.Combine(Cache, Gpu)).ToList());
        Assert.IsTrue(File.Exists(Path.Combine(old, Gpu, "foz_cache.foz")), "the source stays");
        Assert.IsNotNull(CompiledCache.SourceProblem(_game, Cache));
    }

    // ---- damaged or unknown files ----

    [TestMethod]
    [DataRow("data", "truncate")]
    [DataRow("index", "truncate")]
    [DataRow("index", "version")]
    [DataRow("data", "version")]
    [DataRow("data", "magic")]
    public void DamagedOrUnknownGameCache_IsRefused(string which, string damage)
    {
        Arrange();
        string file = Path.Combine(Cache, Gpu, which == "data" ? "foz_cache.foz" : "foz_cache_idx.foz");
        var bytes = File.ReadAllBytes(file);
        if (damage == "truncate") bytes = bytes[..^5];
        else if (damage == "version") bytes[15] = 7;
        else bytes[1] = (byte)'X';
        File.WriteAllBytes(file, bytes);
        var before = Snapshot();

        Assert.IsNotNull(CompiledCache.Compare(Compiled, Cache).Problem);
        Assert.AreEqual(CacheApplyStatus.Failed, CompiledCache.Add(_game, Options()).Status);
        Assert.AreEqual(CacheApplyStatus.Failed, CompiledCache.Replace(_game, Options(yes: true)).Status);
        AssertCache(before);
        Assert.AreEqual(0, Backups());
    }

    [TestMethod]
    public void CorruptCompiledEntry_IsNotCopied()
    {
        Arrange();
        string file = Path.Combine(Compiled, Gpu, "foz_cache.foz");
        var bytes = File.ReadAllBytes(file);
        bytes[^1] ^= 1;
        File.WriteAllBytes(file, bytes);
        var before = Snapshot();
        Assert.AreEqual(CacheApplyStatus.Failed, CompiledCache.Add(_game, Options()).Status);
        Assert.AreEqual(CacheApplyStatus.Failed, CompiledCache.Replace(_game, Options(yes: true)).Status);
        AssertCache(before);
        Assert.AreEqual(0, Backups());
    }

    [TestMethod]
    public void TornTailOfAKilledCompile_IsIgnoredAndRepaired()
    {
        string dir = Path.Combine(Compiled, Gpu);
        WriteDb(dir, 1, 2);
        using (var index = new FileStream(Path.Combine(dir, "foz_cache_idx.foz"), FileMode.Append)) index.Write(new byte[30]);
        Assert.AreEqual(2, FozDb.Read(dir, tolerateTornTail: true).Count);
        Assert.ThrowsExactly<FozException>(() => FozDb.Read(dir));
        FozDb.RepairTail(dir);
        Assert.AreEqual(2, FozDb.Read(dir, verifyPayloads: true).Count);
    }

    // ---- refusals ----

    void Process(int pid, params string[] argv)
    {
        Directory.CreateDirectory(Path.Combine(_proc, pid.ToString()));
        File.WriteAllText(Path.Combine(_proc, pid.ToString(), "cmdline"), string.Join('\0', argv) + '\0');
    }

    [TestMethod]
    [DataRow("game")]
    [DataRow("fossilize")]
    [DataRow("open")]
    [DataRow("compile")]
    [DataRow("disk")]
    public void Add_Refuses_AndWritesNothing(string why)
    {
        Arrange();
        var before = Snapshot();
        var options = Options();
        IDisposable? held = null;
        if (why == "game") Process(100, "Z:\\games\\game.exe");
        if (why == "fossilize") Process(100, "/opt/steam/fossilize_replay", "x.foz");
        if (why == "open")
        {
            Process(100, "something");
            Directory.CreateDirectory(Path.Combine(_proc, "100", "fd"));
            File.CreateSymbolicLink(Path.Combine(_proc, "100", "fd", "3"), Path.Combine(Cache, Gpu, "foz_cache.foz"));
        }
        if (why == "compile") held = CompileWork.TryLock(AppId);
        if (why == "disk") options = options with { FreeSpace = _ => 1000 };

        using (held)
        {
            Assert.AreEqual(CacheApplyStatus.Refused, CompiledCache.Add(_game, options).Status);
            Assert.AreEqual(CacheApplyStatus.Refused, CompiledCache.Replace(_game, options with { Yes = true }).Status);
        }
        AssertCache(before);
        Assert.AreEqual(0, Backups());
    }

    [TestMethod]
    public void Add_Refuses_WhileAnOfflineSessionIsRequested()
    {
        Arrange();
        var before = Snapshot();
        OfflineSessionStore.WriteRequest(new OfflineRequest(AppId, AppId, _game.InstallPath, null, "cli", DateTimeOffset.UtcNow));
        Assert.AreEqual(CacheApplyStatus.Refused, CompiledCache.Add(_game, Options()).Status);
        AssertCache(before);
    }

    // ---- interruptions ----

    sealed class Interrupted : Exception;

    static List<string> Steps(Action<CacheApplyOptions> run, CacheApplyOptions options)
    {
        var steps = new List<string>();
        run(options with { Checkpoint = steps.Add });
        return steps;
    }

    [TestMethod]
    [DataRow("add")]
    [DataRow("replace")]
    public void InterruptedAfterAnyStep_TheNextRunLeavesEitherTheOldOrTheNewCache(string kind)
    {
        CacheApplyResult Run(CacheApplyOptions o) => kind == "add" ? CompiledCache.Add(_game, o) : CompiledCache.Replace(_game, o);
        Arrange();
        var before = Snapshot();
        var steps = Steps(o => Run(o), Options(yes: true));
        var after = Snapshot();
        Assert.IsGreaterThanOrEqualTo(9, steps.Count, string.Join(',', steps));

        for (int stop = 0; stop < steps.Count; stop++)
        {
            Directory.Delete(_data, true);
            Directory.Delete(Cache, true);
            Arrange();
            int n = 0;
            Assert.ThrowsExactly<Interrupted>(() => Run(Options(yes: true, checkpoint: _ => { if (n++ == stop) throw new Interrupted(); })));
            Assert.IsNull(CompiledCache.Recover(_game, Options()), steps[stop]);
            bool complete = stop >= steps.Count - 2;   // the last rename, and the record of it
            AssertCache(complete ? after : before);
            Assert.AreEqual(complete ? 1 : 0, Backups(), steps[stop]);
            foreach (var dir in new[] { Gpu, Gpu2 }) FozDb.Read(Path.Combine(Cache, dir), verifyPayloads: true);
        }
    }

    [TestMethod]
    public void RecoveryWaitsWhileTheGameRuns()
    {
        Arrange();
        var before = Snapshot();
        Assert.ThrowsExactly<Interrupted>(() => CompiledCache.Replace(_game,
            Options(yes: true, checkpoint: s => { if (s.StartsWith("renamed:")) throw new Interrupted(); })));
        var half = Snapshot();
        Process(100, "game.exe");
        Assert.IsNotNull(CompiledCache.Recover(_game, Options()));
        AssertCache(half);
        Directory.Delete(Path.Combine(_proc, "100"), true);
        Assert.IsNull(CompiledCache.Recover(_game, Options()));
        AssertCache(before);
    }

    [TestMethod]
    public void InterruptedUndo_IsFinishedByTheNextRun()
    {
        Arrange();
        var before = Snapshot();
        CompiledCache.Add(_game, Options());
        var steps = Steps(o => CompiledCache.Undo(_game, o), Options());
        AssertCache(before);
        for (int stop = 0; stop < steps.Count; stop++)
        {
            Directory.Delete(_data, true);
            Directory.Delete(Cache, true);
            Arrange();
            CompiledCache.Add(_game, Options());
            int n = 0;
            Assert.ThrowsExactly<Interrupted>(() => CompiledCache.Undo(_game, Options(checkpoint: _ => { if (n++ == stop) throw new Interrupted(); })));
            Assert.IsNull(CompiledCache.Recover(_game, Options()), steps[stop]);
            AssertCache(before);
            Assert.AreEqual(0, Backups());
        }
    }

    // ---- clearing and scanning ----

    [TestMethod]
    public async Task ClearCache_OnMesa_DeletesOnlyWhatWasCompiled()
    {
        Arrange();
        CompiledCache.Add(_game, Options());
        var cache = Snapshot();
        await new MesaBackend().ClearGameCacheAsync(AppId, GameSource.Steam);
        Assert.IsFalse(Directory.Exists(Compiled));
        AssertCache(cache);
        Assert.AreEqual(1, Backups());

        WriteDb(Path.Combine(Compiled, Gpu), 1);
        CompiledCache.ClearAll();
        Assert.IsFalse(Directory.Exists(Compiled));
        AssertCache(cache);
        Assert.AreEqual(1, Backups());
    }

    sealed class Source(GameInfo game) : IGameSource
    {
        public GameSource SourceType => GameSource.Steam;
        public Task<IReadOnlyList<GameInfo>> DiscoverGamesAsync(CancellationToken t = default) => Task.FromResult<IReadOnlyList<GameInfo>>([game]);
        public Task<SourceDiagnostic> DiagnoseAsync(CancellationToken t = default) => throw new NotSupportedException();
    }

    async Task<GameInfo> Scan() => (await new GameManager([new Source(_game)]).ScanAllGamesAsync(new MesaBackend(),
        preloadedDriverInfo: new DriverInfo(GpuVendor.Amd, "gpu", "Mesa", "1", "", 0, 0, 0, 0, 0, DriverCacheStatus.Healthy, null)))[0];

    [TestMethod]
    public async Task Scan_ReportsTheCompiledCache_AndIgnoresKeysWarmedElsewhere()
    {
        Arrange();
        // a compile made into another destination by an older version
        Directory.CreateDirectory(RecorderManager.GameDir(AppId));
        File.WriteAllText(RecorderManager.WarmedKeysPath(AppId), "stamp\n");
        var game = await Scan();
        Assert.AreEqual(CacheState.NeedsCompilation, game.State, "no stamp in the compile folder");
        Assert.AreEqual(3, game.CacheApply!.New);

        File.WriteAllText(Path.Combine(Compiled, "shaderless_runtime.stamp"), "x");
        Assert.AreNotEqual(CacheState.NeedsCompilation, (await Scan()).State);
        File.WriteAllText(Path.Combine(Compiled, "shaderless_incomplete"), "");
        Assert.AreEqual(CacheState.NeedsCompilation, (await Scan()).State, "a stopped compile isn't ready");
    }
}
