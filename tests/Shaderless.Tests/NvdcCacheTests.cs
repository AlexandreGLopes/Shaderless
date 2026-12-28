using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Shaderless.Core.Drivers;
using Shaderless.Core.Games;
using Shaderless.Core.Models;

namespace Shaderless.Tests;

/// <summary>Section 6.8 of docs/offline-eac-session.md, with synthetic NVDC pairs (header, _NVDICT_, records with any payload).</summary>
[TestClass]
public partial class NvdcCacheTests
{
    const string AppId = "1234567", Leaf = "aa11/bb22", OtherLeaf = "cc33/dd44";
    static readonly byte[] Header = Head("CDVN"), OtherHeader = Head("NVDC");

    string _root = null!, _data = null!, _proc = null!;
    GameInfo _game = null!;

    [TestInitialize]
    public void Init()
    {
        _root = Directory.CreateTempSubdirectory("shaderless-nvdc-").FullName;
        _data = Path.Combine(_root, "data");
        _proc = Path.Combine(_root, "proc");
        Directory.CreateDirectory(_data);
        Directory.CreateDirectory(_proc);
        Shaderless.Core.AppPaths.TestDataDirOverride = _data;
        string install = Path.Combine(_root, "library", "steamapps", "common", "Test Game");
        Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(install, "game.exe"), "MZ");
        _game = new(AppId, "Test Game", GameSource.Steam, install, Path.Combine(install, "game.exe"), null, null, GameEngine.Unknown,
            CacheState.NeedsCompilation, 100, 0, null);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Shaderless.Core.AppPaths.TestDataDirOverride = null;
        Directory.Delete(_root, true);
    }

    string Cache => Path.Combine(_root, "library", "steamapps", "shadercache", AppId);
    string Compiled => CompiledCache.PathFor(AppId);
    string GameLeaf(string leaf = Leaf) => Path.Combine(Cache, "nvidiav1", "GLCache", leaf);
    string CompiledLeaf(string leaf = Leaf) => Path.Combine(Compiled, "nvidiav1", "GLCache", leaf);

    CacheApplyOptions Options(bool yes = false, Action<string>? checkpoint = null, long maxPart = ProtonRunner.DefaultMaxNvidiaPartBytes) =>
        new() { ProcRoot = _proc, Yes = yes, Checkpoint = checkpoint, MaxPartBytes = maxPart, HookCheck = _ => null };

    // ---- synthetic pairs, written independently of the code under test ----

    static byte[] Head(string magic)
    {
        var h = new byte[32];
        Encoding.ASCII.GetBytes(magic).CopyTo(h, 0);
        h[4] = 7;
        return h;
    }

    static readonly ulong DictTag = BinaryPrimitives.ReadUInt64LittleEndian("_NVDICT_"u8);

    static byte[] Payload(int id) => Encoding.ASCII.GetBytes($"payload {id} {new string('p', id % 5)}");

    static byte[] Record(byte[] payload)
    {
        var r = new byte[32 + payload.Length];
        r[0] = 0x9d; r[1] = 0xa1; r[2] = 0x46; r[3] = 0x98;
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(28), (uint)payload.Length);
        payload.CopyTo(r, 32);
        return r;
    }

    static byte[] DictPayload(uint dictId)
    {
        var p = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(p, 0xEC30A437u);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(4), dictId);
        return p;
    }

    static byte[] TocEntry(ulong k0, ulong k1, long offset, int size)
    {
        var e = new byte[24];
        BinaryPrimitives.WriteUInt64LittleEndian(e, k0);
        BinaryPrimitives.WriteUInt64LittleEndian(e.AsSpan(8), k1);
        BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(16), (uint)offset);
        BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(20), (uint)size);
        return e;
    }

    /// <summary>A pair with the dictionary record first (when <paramref name="dictId"/> isn't 0) and one record per id.</summary>
    static void WritePair(string dir, string name, byte[] header, uint dictId, params int[] ids)
    {
        Directory.CreateDirectory(dir);
        using var bin = new MemoryStream();
        using var toc = new MemoryStream();
        bin.Write(header);
        toc.Write(header);
        if (dictId != 0)
        {
            var dict = Record(DictPayload(dictId));
            toc.Write(TocEntry(1, DictTag, bin.Position, dict.Length - 32));
            bin.Write(dict);
        }
        foreach (int id in ids)
        {
            var payload = Payload(id);
            toc.Write(TocEntry((ulong)id, (ulong)id * 31 + 5, bin.Position, payload.Length));
            bin.Write(Record(payload));
        }
        File.WriteAllBytes(Path.Combine(dir, name + ".bin"), bin.ToArray());
        File.WriteAllBytes(Path.Combine(dir, name + ".toc"), toc.ToArray());
    }

    /// <summary>The keys (the _NVDICT_ entry apart) of every index in <paramref name="dir"/>, by file name.</summary>
    static Dictionary<string, List<int>> Ids(string dir) => Directory.GetFiles(dir, "*.toc").ToDictionary(Path.GetFileNameWithoutExtension, t =>
    {
        var bytes = File.ReadAllBytes(t);
        var ids = new List<int>();
        for (int pos = 32; pos + 24 <= bytes.Length; pos += 24)
            if (BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(pos + 8)) != DictTag) ids.Add((int)BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(pos)));
        return ids;
    })!;

    static uint DictOf(string tocPath)
    {
        var bytes = File.ReadAllBytes(tocPath);
        Assert.AreEqual(DictTag, BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(32 + 8)), "the dictionary entry comes first");
        var bin = File.ReadAllBytes(Path.ChangeExtension(tocPath, ".bin"));
        Assert.AreEqual(32u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(32 + 16)));
        return BinaryPrimitives.ReadUInt32LittleEndian(bin.AsSpan(36 + 32));
    }

    /// <summary>The game: Steam's file {1,2,3}, its merged cache {3,4} and part 2 {8}, another leaf {100,101}. Compiled: merged {3,4,5,6}
    /// and part1 {6,7} (the game's dictionary unless <paramref name="compiledDict"/> says otherwise), and a leaf of its own {200}.</summary>
    void Arrange(byte[]? compiledHeader = null, uint compiledDict = 0x22)
    {
        WritePair(GameLeaf(), "steam_shader_cache", Header, 0x11, 1, 2, 3);
        WritePair(GameLeaf(), "steamapp_merged_shader_cache", Header, 0x22, 3, 4);
        WritePair(GameLeaf(), "shaderless_part2", Header, 0x22, 8);
        WritePair(GameLeaf(OtherLeaf), "steamapp_merged_shader_cache", Header, 0x22, 100, 101);
        WritePair(CompiledLeaf(), "steamapp_merged_shader_cache", compiledHeader ?? Header, compiledDict, 3, 4, 5, 6);
        WritePair(CompiledLeaf(), "shaderless_part1", compiledHeader ?? Header, compiledDict, 6, 7);
        WritePair(CompiledLeaf("ee55/ff66"), "steamapp_merged_shader_cache", compiledHeader ?? Header, compiledDict, 200);
    }

    Dictionary<string, string> Snapshot() => !Directory.Exists(Cache) ? [] :
        Directory.GetFiles(Cache, "*", SearchOption.AllDirectories).ToDictionary(
            f => Path.GetRelativePath(Cache, f), f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));

    void AssertCache(Dictionary<string, string> expected) =>
        CollectionAssert.AreEqual(expected.OrderBy(p => p.Key).ToList(), Snapshot().OrderBy(p => p.Key).ToList());

    int Backups() => Directory.Exists(CompiledCache.BackupRoot(AppId)) ? Directory.GetDirectories(CompiledCache.BackupRoot(AppId)).Length : 0;

    void Process(int pid, params string[] argv)
    {
        Directory.CreateDirectory(Path.Combine(_proc, pid.ToString()));
        File.WriteAllText(Path.Combine(_proc, pid.ToString(), "cmdline"), string.Join('\0', argv) + '\0');
    }

    // ---- compare ----

    [TestMethod]
    public void Compare_CountsNewCommonAndOnlyGame_PerLeaf_IgnoringTheDictionaryEntry()
    {
        Arrange();
        var c = CompiledCache.Compare(Compiled, Cache);
        Assert.IsNull(c.Problem);
        Assert.AreEqual(4L, c.New, "5, 6 and 7 in the first leaf, 200 in the leaf the game doesn't have");
        Assert.AreEqual(2L, c.Common, "3 and 4");
        Assert.AreEqual(1L + 2 + 2, c.OnlyGame, "Steam's 1 and 2, the game's 8, and a leaf the compile doesn't have: 100 and 101");
    }

    [TestMethod]
    public void Compare_ReadsNothingFromTheCompiledFolderThatIsEmpty()
    {
        Directory.CreateDirectory(Compiled);
        Assert.AreEqual(new CacheComparison(0, 0, 0), CompiledCache.Compare(Compiled, Cache));
        Assert.AreEqual(CacheApplyStatus.Nothing, CompiledCache.Add(_game, Options()).Status);
    }

    [TestMethod]
    public void Summarize_FeedsTheCard()
    {
        Arrange();
        var info = CompiledCache.Summarize(_game);
        Assert.AreEqual(4L, info.New);
        Assert.AreEqual(2L, info.Common);
        Assert.IsGreaterThan(0L, info.CompiledBytes);
        Assert.IsFalse(info.HasBackup);
    }

    // ---- add ----

    [TestMethod]
    public void Add_WritesOnlyNewRecordsInNewParts_StartingWithTheCompiledDictionary_AndTouchesNothingElse()
    {
        Arrange();
        var before = Snapshot();
        var result = CompiledCache.Add(_game, Options());
        Assert.AreEqual(CacheApplyStatus.Done, result.Status, result.Message);

        var after = Snapshot();
        foreach (var (file, hash) in before) Assert.AreEqual(hash, after[file], file);   // the old files are untouched
        var added = after.Keys.Except(before.Keys).Order().ToList();
        CollectionAssert.AreEqual(new[]
        {
            Path.Combine("nvidiav1", "GLCache", "aa11", "bb22", "shaderless_part3.bin"),
            Path.Combine("nvidiav1", "GLCache", "aa11", "bb22", "shaderless_part3.toc"),
            Path.Combine("nvidiav1", "GLCache", "ee55", "ff66", "shaderless_part1.bin"),
            Path.Combine("nvidiav1", "GLCache", "ee55", "ff66", "shaderless_part1.toc"),
        }, added, "N is the highest the game has plus one");

        var part = Ids(GameLeaf())["shaderless_part3"];
        CollectionAssert.AreEquivalent(new[] { 5, 6, 7 }, part);
        Assert.AreEqual(0x22u, DictOf(Path.Combine(GameLeaf(), "shaderless_part3.toc")), "the part carries its own dictionary record");
        CollectionAssert.AreEqual(Header, File.ReadAllBytes(Path.Combine(GameLeaf(), "shaderless_part3.toc"))[..32]);
        CollectionAssert.AreEqual(Header, File.ReadAllBytes(Path.Combine(GameLeaf(), "shaderless_part3.bin"))[..32]);
        Assert.IsTrue(new NvdcCacheTestsReader(GameLeaf()).PayloadsMatch("shaderless_part3", 5, 6, 7));
        Assert.AreEqual(1, Backups());
    }

    [TestMethod]
    public void Add_IsIdempotent()
    {
        Arrange();
        Assert.AreEqual(CacheApplyStatus.Done, CompiledCache.Add(_game, Options()).Status);
        var once = Snapshot();
        var again = CompiledCache.Add(_game, Options());
        Assert.AreEqual(CacheApplyStatus.Nothing, again.Status, again.Message);
        AssertCache(once);
        Assert.AreEqual(1, Backups());
        var c = CompiledCache.Compare(Compiled, Cache);
        Assert.AreEqual(0L, c.New);
    }

    [TestMethod]
    public void Add_RespectsThePartLimit_BySplittingIntoMoreParts()
    {
        Arrange();
        WritePair(CompiledLeaf(), "shaderless_part1", Header, 0x22, Enumerable.Range(300, 40).ToArray());
        const long limit = 600;
        var result = CompiledCache.Add(_game, Options(maxPart: limit));
        Assert.AreEqual(CacheApplyStatus.Done, result.Status, result.Message);
        var parts = Directory.GetFiles(GameLeaf(), "shaderless_part*.bin").Where(f => !f.EndsWith("part2.bin")).ToList();
        Assert.IsGreaterThan(2, parts.Count);
        foreach (var part in parts)
        {
            Assert.IsLessThanOrEqualTo(limit, new FileInfo(part).Length, part);
            Assert.AreEqual(0x22u, DictOf(Path.ChangeExtension(part, ".toc")), part);
        }
        var all = Ids(GameLeaf()).Where(p => p.Key.StartsWith("shaderless_part") && p.Key != "shaderless_part2").SelectMany(p => p.Value).Order().ToList();
        CollectionAssert.AreEqual(new[] { 5, 6 }.Concat(Enumerable.Range(300, 40)).Order().ToList(), all.Distinct().Order().ToList());
        Assert.AreEqual(all.Count, all.Distinct().Count(), "no entry twice");
    }

    [TestMethod]
    public void Add_RefusesWhenTheHeaderDiffers_AndSuggestsReplace()
    {
        Arrange(compiledHeader: OtherHeader);
        var before = Snapshot();
        var result = CompiledCache.Add(_game, Options());
        Assert.AreEqual(CacheApplyStatus.Refused, result.Status);
        StringAssert.Contains(result.Message, "Replace");
        AssertCache(before);
        Assert.AreEqual(0, Backups());
    }

    [TestMethod]
    public void Add_RefusesAnotherDictionaryThanTheGames_InEveryFolderOrNone()
    {
        Arrange(compiledDict: 0x33);   // against the game's 0x22; ee55/ff66 has no game cache and would be accepted alone
        var before = Snapshot();
        var result = CompiledCache.Add(_game, Options());
        Assert.AreEqual(CacheApplyStatus.Refused, result.Status, result.Message);
        StringAssert.Contains(result.Message, "Compile again");
        AssertCache(before);
        Assert.AreEqual(0, Backups());
    }

    [TestMethod]
    public void Add_AcceptsAnyDictionary_InAFolderWithoutGameCache()
    {
        WritePair(GameLeaf(), "steamapp_merged_shader_cache", Header, 0x22, 1);
        WritePair(CompiledLeaf(OtherLeaf), "steamapp_merged_shader_cache", Header, 0x33, 2);
        var result = CompiledCache.Add(_game, Options());
        Assert.AreEqual(CacheApplyStatus.Done, result.Status, result.Message);
        Assert.AreEqual(0x33u, DictOf(Path.Combine(GameLeaf(OtherLeaf), "shaderless_part1.toc")));
    }

    [TestMethod]
    public void Add_CreatesAMissingLeaf_AndUndoRemovesIt()
    {
        Arrange();
        var before = Snapshot();
        CompiledCache.Add(_game, Options());
        Assert.IsTrue(Directory.Exists(GameLeaf("ee55/ff66")));
        var undo = CompiledCache.Undo(_game, Options());
        Assert.AreEqual(CacheApplyStatus.Done, undo.Status, undo.Message);
        AssertCache(before);
        Assert.AreEqual(0, Backups());
    }

    [TestMethod]
    public void Add_AboveTheThreshold_Asks()
    {
        Arrange();
        var before = Snapshot();
        Assert.AreEqual(CacheApplyStatus.NeedsConfirmation, CompiledCache.Add(_game, Options() with { LargeAddThreshold = 3 }).Status);
        AssertCache(before);
        Assert.AreEqual(CacheApplyStatus.Done, CompiledCache.Add(_game, Options(yes: true) with { LargeAddThreshold = 3 }).Status);
    }

    // ---- replace ----

    [TestMethod]
    public void Replace_AsksWithTheCountLost_ThenSwapsThePairs_KeepingSteamsAndTheOtherLeaves()
    {
        Arrange();
        var before = Snapshot();
        var ask = CompiledCache.Replace(_game, Options());
        Assert.AreEqual(CacheApplyStatus.NeedsConfirmation, ask.Status);
        StringAssert.Contains(ask.Message, "lose 1 shaders", "only 8: 1 and 2 are in Steam's file, which stays");
        AssertCache(before);

        var done = CompiledCache.Replace(_game, Options(yes: true));
        Assert.AreEqual(CacheApplyStatus.Done, done.Status, done.Message);
        var ids = Ids(GameLeaf());
        CollectionAssert.AreEquivalent(new[] { "steam_shader_cache", "steamapp_merged_shader_cache", "shaderless_part1" }, ids.Keys.ToList());
        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, ids["steam_shader_cache"]);
        CollectionAssert.AreEqual(new[] { 3, 4, 5, 6 }, ids["steamapp_merged_shader_cache"]);
        CollectionAssert.AreEqual(new[] { 6, 7 }, ids["shaderless_part1"]);
        Assert.AreEqual(before[Path.Combine("nvidiav1", "GLCache", "aa11", "bb22", "steam_shader_cache.bin")],
            Snapshot()[Path.Combine("nvidiav1", "GLCache", "aa11", "bb22", "steam_shader_cache.bin")]);
        CollectionAssert.AreEqual(new[] { 100, 101 }, Ids(GameLeaf(OtherLeaf))["steamapp_merged_shader_cache"]);   // not compiled: stays
        CollectionAssert.AreEqual(new[] { 200 }, Ids(GameLeaf("ee55/ff66"))["steamapp_merged_shader_cache"]);

        var undo = CompiledCache.Undo(_game, Options());
        Assert.AreEqual(CacheApplyStatus.Done, undo.Status, undo.Message);
        AssertCache(before);
    }

    [TestMethod]
    public void Replace_WithNothingNew_AndNothingToLose_DoesNothing()
    {
        Arrange();
        Directory.Delete(Path.Combine(Cache, "nvidiav1"), true);
        CompiledCache.Replace(_game, Options(yes: true));   // the game now has the compiled files
        var after = CompiledCache.Replace(_game, Options(yes: true));
        Assert.AreEqual(CacheApplyStatus.Nothing, after.Status);
    }

    // ---- safety ----

    [TestMethod]
    [DataRow("game")]
    [DataRow("fossilize")]
    [DataRow("open")]
    [DataRow("compile")]
    [DataRow("disk")]
    [DataRow("hook-running")]
    [DataRow("hook-missing")]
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
            File.WriteAllBytes(Path.Combine(GameLeaf(), "steamapp_shader_cache.bin"), [1]);   // the game's writable file, not touched by Add
            File.CreateSymbolicLink(Path.Combine(_proc, "100", "fd", "3"), Path.Combine(GameLeaf(), "steamapp_shader_cache.bin"));
            before = Snapshot();
        }
        if (why == "hook-running")
        {
            Process(100, "python3", "/steam/compatibilitytools.d/GE/proton", "waitforexitandrun", "/games/game.exe");
            File.WriteAllText(Path.Combine(_proc, "100", "environ"), $"HOME=/x\0SteamAppId={AppId}\0");
        }
        if (why == "hook-missing") options = options with { HookCheck = _ => "the hook isn't installed" };
        if (why == "compile") held = CompileWork.TryLock(AppId);
        if (why == "disk") options = options with { FreeSpace = _ => 1000 };

        using (held)
            Assert.AreEqual(CacheApplyStatus.Refused, CompiledCache.Add(_game, options).Status);
        AssertCache(before);
        Assert.AreEqual(0, Backups());
    }

    [TestMethod]
    public void AProtonScriptOfAnotherGame_DoesNotBlock()
    {
        Arrange();
        Process(100, "python3", "/steam/compatibilitytools.d/GE/proton", "waitforexitandrun", "/games/other.exe");
        File.WriteAllText(Path.Combine(_proc, "100", "environ"), "SteamAppId=999\0");
        Assert.AreEqual(CacheApplyStatus.Done, CompiledCache.Add(_game, Options()).Status);
    }

    [TestMethod]
    public void Replace_NeverNeedsTheHook_WhenTheCompiledFilesAreOnlyTheMergedOne()
    {
        WritePair(GameLeaf(), "steamapp_merged_shader_cache", Header, 0x22, 3);
        WritePair(CompiledLeaf(), "steamapp_merged_shader_cache", Header, 0x33, 3, 4);
        var options = Options(yes: true) with { HookCheck = _ => "no hook" };
        Assert.AreEqual(CacheApplyStatus.Done, CompiledCache.Replace(_game, options).Status);
    }

    [TestMethod]
    public void Add_RefusesWithACorruptCompiledRecord_AndWritesNothing()
    {
        Arrange();
        var bin = Path.Combine(CompiledLeaf(), "shaderless_part1.bin");
        var bytes = File.ReadAllBytes(bin);
        int lastRecord = bytes.Length - (32 + Payload(7).Length);   // break the magic of the last record, which is new
        bytes[lastRecord] = 0;
        File.WriteAllBytes(bin, bytes);
        var before = Snapshot();
        var result = CompiledCache.Add(_game, Options());
        Assert.AreEqual(CacheApplyStatus.Failed, result.Status, result.Message);
        AssertCache(before);
        Assert.AreEqual(0, Backups());
        Assert.AreEqual(0, Directory.GetFiles(Cache, "*.shaderless-tmp", SearchOption.AllDirectories).Length);
    }

    // ---- interruptions ----

    sealed class Interrupted : Exception;

    [TestMethod]
    [DataRow("add")]
    [DataRow("replace")]
    public void InterruptedAfterAnyStep_TheNextRunLeavesEitherTheOldOrTheNewCache(string kind)
    {
        CacheApplyResult Run(CacheApplyOptions o) => kind == "add" ? CompiledCache.Add(_game, o) : CompiledCache.Replace(_game, o);
        Arrange();
        var before = Snapshot();
        var steps = new List<string>();
        Run(Options(yes: true, checkpoint: steps.Add));
        var after = Snapshot();
        Assert.IsTrue(steps.Any(s => s.StartsWith("renamed:") && s.EndsWith(".bin")) && steps.Any(s => s.StartsWith("renamed:") && s.EndsWith(".toc")), string.Join(',', steps));
        if (kind == "replace") Assert.IsTrue(steps.Any(s => s.StartsWith("deleted:")), string.Join(',', steps));
        // the .bin of every pair is moved before its .toc
        foreach (var name in steps.Where(s => s.EndsWith(".toc") && s.StartsWith("renamed:")).Select(s => s["renamed:".Length..^4]))
            Assert.IsLessThan(steps.IndexOf($"renamed:{name}.toc"), steps.IndexOf($"renamed:{name}.bin"), name);

        for (int stop = 0; stop < steps.Count; stop++)
        {
            Directory.Delete(_data, true);
            Directory.Delete(Cache, true);
            Arrange();
            int n = 0;
            Assert.ThrowsExactly<Interrupted>(() => Run(Options(yes: true, checkpoint: _ => { if (n++ == stop) throw new Interrupted(); })));
            Assert.IsNull(CompiledCache.Recover(_game, Options()), steps[stop]);
            bool complete = stop >= steps.Count - 2;   // the last step, and the record of it
            AssertCache(complete ? after : before);
            Assert.AreEqual(complete ? 1 : 0, Backups(), steps[stop]);
            Assert.AreEqual(0, Directory.GetFiles(Cache, "*.shaderless-tmp", SearchOption.AllDirectories).Length, steps[stop]);
            Assert.IsTrue(new NvdcCacheTestsReader(GameLeaf()).AllReadable(), steps[stop]);
        }
    }

    // ---- scope ----

    [TestMethod]
    public void ClearAllCaches_OnNvidia_KeepsTheNativeSteamCache_AndDeletesWhatWasCompiled()
    {
        Arrange();
        var before = Snapshot();
        new NvidiaBackend().ClearAllCachesAsync().GetAwaiter().GetResult();
        Assert.IsFalse(Directory.Exists(Compiled));
        AssertCache(before);
    }

    [TestMethod]
    public void TheGamesOwnGlCache_JoinsTheDictionaryDonors_OnlyWhenCompilingApart()
    {
        Arrange();
        string glCache = Path.Combine(Compiled, "nvidiav1", "GLCache");
        var apart = ProtonRunner.GetNvidiaDictionaryDonorRoots(_game, glCache, "", compiledApart: true);
        Assert.IsTrue(apart.Contains(Path.Combine(Cache, "nvidiav1", "GLCache")), string.Join(';', apart));
        var direct = ProtonRunner.GetNvidiaDictionaryDonorRoots(_game, Path.Combine(Cache, "nvidiav1", "GLCache"), "");
        Assert.AreEqual(1, direct.Count);
    }

    [TestMethod]
    public void AnOldCompileWithAStamp_IsJustTheGamesCache_NothingIsMigrated()
    {
        WritePair(GameLeaf(), "steamapp_merged_shader_cache", Header, 0x22, 1, 2);
        File.WriteAllText(Path.Combine(Cache, "shaderless_runtime.stamp"), "old");
        var before = Snapshot();
        Assert.AreEqual(new CacheComparison(0, 0, 0), CompiledCache.Compare(Compiled, Cache));
        Assert.AreEqual(CacheApplyStatus.Nothing, CompiledCache.Add(_game, Options()).Status);
        AssertCache(before);
        Assert.IsFalse(Directory.Exists(Compiled));
    }

    /// <summary>Reads what a part holds back, again independently.</summary>
    sealed class NvdcCacheTestsReader(string dir)
    {
        public bool AllReadable() => Directory.GetFiles(dir, "*.toc").All(Readable);

        static bool Readable(string toc)
        {
            var t = File.ReadAllBytes(toc);
            var b = File.ReadAllBytes(Path.ChangeExtension(toc, ".bin"));
            if ((t.Length - 32) % 24 != 0) return false;
            for (int pos = 32; pos + 24 <= t.Length; pos += 24)
            {
                long off = BinaryPrimitives.ReadUInt32LittleEndian(t.AsSpan(pos + 16));
                uint size = BinaryPrimitives.ReadUInt32LittleEndian(t.AsSpan(pos + 20));
                if (off < 32 || off + 32 + size > b.Length || BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan((int)off + 28)) != size) return false;
            }
            return true;
        }

        public bool PayloadsMatch(string name, params int[] ids)
        {
            var t = File.ReadAllBytes(Path.Combine(dir, name + ".toc"));
            var b = File.ReadAllBytes(Path.Combine(dir, name + ".bin"));
            var found = new Dictionary<int, byte[]>();
            for (int pos = 32; pos + 24 <= t.Length; pos += 24)
            {
                if (BinaryPrimitives.ReadUInt64LittleEndian(t.AsSpan(pos + 8)) == DictTag) continue;
                int off = (int)BinaryPrimitives.ReadUInt32LittleEndian(t.AsSpan(pos + 16)), size = (int)BinaryPrimitives.ReadUInt32LittleEndian(t.AsSpan(pos + 20));
                found[(int)BinaryPrimitives.ReadUInt64LittleEndian(t.AsSpan(pos))] = b[(off + 32)..(off + 32 + size)];
            }
            return ids.All(id => found.TryGetValue(id, out var p) && p.SequenceEqual(Payload(id)));
        }
    }
}
