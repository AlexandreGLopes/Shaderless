using Shaderless.Core.Drivers;
using Shaderless.Core.Games;
using Shaderless.Core.Models;

namespace Shaderless.Tests;

/// <summary>Section 6.9 of docs/offline-eac-session.md, part 1: the generated user_settings.py, run by python3.</summary>
public partial class NvdcCacheTests
{
    string GlRoot => Path.Combine(Cache, "nvidiav1", "GLCache");

    /// <summary>Runs the hook as Steam would and returns its read-only list, which the C# one must equal.</summary>
    string RunHook(long maxPart = ProtonRunner.DefaultMaxNvidiaPartBytes)
    {
        string script = Path.Combine(_root, "user_settings.py");
        File.WriteAllText(script, ProtonRunner.BuildProtonUserSettingsScript(new AppSettings(MaxCacheSizeGb: 25), maxPart));
        var psi = new System.Diagnostics.ProcessStartInfo("python3") { RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("import runpy, sys; print(runpy.run_path(sys.argv[1])['user_settings']['__GL_SHADER_DISK_CACHE_READ_ONLY_APP_NAME'])");
        psi.ArgumentList.Add(script);
        foreach (var name in new[] { "STEAM_COMPAT_DATA_PATH", "__GL_SHADER_DISK_CACHE_PATH", "__GL_SHADER_DISK_CACHE_READ_ONLY_APP_NAME", "GAME_NAME" })
            psi.Environment.Remove(name);
        psi.Environment["STEAM_COMPAT_SHADER_PATH"] = Cache;
        using var process = System.Diagnostics.Process.Start(psi)!;
        string output = process.StandardOutput.ReadToEnd().Trim(), error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.AreEqual(0, process.ExitCode, error);
        Assert.AreEqual(output, ProtonRunner.BuildNvidiaReadOnlyAppNames(GlRoot), "Python and C# give the same list");
        return output;
    }

    [TestMethod]
    [DataRow(-10)]
    [DataRow(10)]
    public void Hook_ReadsThePart_WhicheverFolderIsNewest(int otherAgeMinutes)
    {
        WritePair(GameLeaf(), "steamapp_merged_shader_cache", Header, 0x22, 1, 2);
        WritePair(GameLeaf(), "shaderless_part1", Header, 0x22, 3);
        WritePair(GameLeaf(OtherLeaf), "steamapp_merged_shader_cache", Header, 0x22, 9);
        foreach (var file in Directory.GetFiles(GameLeaf(OtherLeaf)))
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(otherAgeMinutes));

        Assert.AreEqual("steamapp_merged_shader_cache;shaderless_part1;steam_shader_cache", RunHook());
    }

    [TestMethod]
    public void Hook_ListsThePartsOfEveryFolder_Once()
    {
        WritePair(GameLeaf(), "shaderless_part1", Header, 0x22, 1);
        WritePair(GameLeaf(OtherLeaf), "shaderless_part1", Header, 0x22, 2);
        WritePair(GameLeaf(OtherLeaf), "shaderless_part2", Header, 0x22, 3);

        Assert.AreEqual("steamapp_merged_shader_cache;shaderless_part1;shaderless_part2;steam_shader_cache", RunHook());
    }

    [TestMethod]
    public void Hook_KeepsAName_ThatConflictsInOneFolderOnly()
    {
        WritePair(GameLeaf(), "steamapp_merged_shader_cache", Header, 0x22, 1);
        WritePair(GameLeaf(), "shaderless_part1", Header, 0x33, 2);
        WritePair(GameLeaf(OtherLeaf), "steamapp_merged_shader_cache", Header, 0x33, 3);
        WritePair(GameLeaf(OtherLeaf), "shaderless_part1", Header, 0x33, 4);

        Assert.AreEqual("steamapp_merged_shader_cache;shaderless_part1;steam_shader_cache", RunHook());
    }

    [TestMethod]
    public void Hook_LeavesOutAPartWithAnotherDictionary_AndKeepsIt()
    {
        WritePair(GameLeaf(), "steamapp_merged_shader_cache", Header, 0x22, 1);
        WritePair(GameLeaf(), "shaderless_part1", Header, 0x33, 2);
        var before = Snapshot();

        Assert.AreEqual("steamapp_merged_shader_cache;steam_shader_cache", RunHook());
        AssertCache(before);
    }

    [TestMethod]
    public void Hook_DeletesNothingOfAnotherDictionary_AndJoinsTheRest()
    {
        WritePair(GameLeaf(), "steamapp_merged_shader_cache", Header, 0x22, 1);
        WritePair(GameLeaf(), "shaderless_part1", Header, 0x33, 2);
        WritePair(GameLeaf(), "steamapp_shader_cache0", Header, 0x22, 3);
        WritePair(GameLeaf(), "steamapp_shader_cache1", Header, 0x33, 4);
        var before = Snapshot();

        RunHook();

        var after = Snapshot();
        foreach (var file in before.Keys.Where(f => f.Contains("shaderless_part1") || f.Contains("steamapp_shader_cache1")))
            Assert.AreEqual(before[file], after[file], file);
        var ids = Ids(GameLeaf());
        CollectionAssert.AreEquivalent(new[] { 1, 3 }, ids["steamapp_merged_shader_cache"]);
        Assert.IsFalse(ids.ContainsKey("steamapp_shader_cache0"), "joined");

        RunHook();
        AssertCache(after);
    }

    [TestMethod]
    public void Hook_DoesNotDeleteTheGamesEntries_WhenOnlyAPartHasAnotherDictionary()
    {
        WritePair(GameLeaf(), "shaderless_part1", Header, 0x33, 1);
        WritePair(GameLeaf(), "steamapp_shader_cache0", Header, 0x22, 2, 3);
        var before = Snapshot();

        RunHook();
        AssertCache(before);
        RunHook();
        AssertCache(before);
    }

    [TestMethod]
    public void Hook_NeverWritesIntoAPartOfAnotherDictionary()
    {
        WritePair(GameLeaf(), "steamapp_merged_shader_cache", Header, 0x22, 1);
        WritePair(GameLeaf(), "shaderless_part1", Header, 0x33, 2);
        WritePair(GameLeaf(), "steamapp_shader_cache0", Header, 0x22, 10, 11, 12, 13, 14);
        var before = Snapshot();

        RunHook(maxPart: 256);   // the merged file fills up, and part1 would be next

        var after = Snapshot();
        foreach (var file in before.Keys.Where(f => f.Contains("shaderless_part1")))
            Assert.AreEqual(before[file], after[file], file);
        var ids = Ids(GameLeaf());
        Assert.IsTrue(ids.ContainsKey("shaderless_part2"));
        CollectionAssert.AreEquivalent(new[] { 1, 10, 11, 12, 13, 14 },
            ids.Where(p => p.Key != "shaderless_part1").SelectMany(p => p.Value).ToList());
    }

    [TestMethod]
    public void Hook_OfAnEarlierVersion_IsRewritten()
    {
        var settings = new AppSettings(MaxCacheSizeGb: 25);
        string proton = Path.Combine(_root, "proton");
        Directory.CreateDirectory(proton);
        string file = Path.Combine(proton, "user_settings.py");
        File.WriteAllText(file, "# shaderless-glcache-merge-v9 max_gb=25\n");

        // with the override only the given folder is touched, never the Protons installed on this machine
        string? previous = Shaderless.Core.SettingsManager.TestSettingsPathOverride;
        Shaderless.Core.SettingsManager.TestSettingsPathOverride = Path.Combine(_root, "settings.json");
        try { ProtonRunner.EnsureProtonLocalShaderCacheSetting(proton, null, settings); }
        finally { Shaderless.Core.SettingsManager.TestSettingsPathOverride = previous; }

        Assert.AreEqual(ProtonRunner.BuildProtonUserSettingsScript(settings), File.ReadAllText(file));
    }

    // ---- items 6 and 7 ----

    static readonly string Changed = "game cache dictionary changed";
    string CompiledGl => Path.Combine(Compiled, "nvidiav1", "GLCache");
    string? Reason() => ProtonRunner.GetGameCacheDictionaryMismatchReason(_game, Compiled);
    List<ProtonRunner.NvidiaDictSeed> Seeds() => ProtonRunner.CaptureNvidiaDictionarySeedsApart(GlRoot, [CompiledGl, GlRoot]);
    static Dictionary<string, uint> ByLeaf(IEnumerable<ProtonRunner.NvidiaDictSeed> seeds) => seeds.ToDictionary(s => s.RelativeLeafDir, s => s.DictId);
    static void Age(string dir, int minutes)
    {
        foreach (var file in Directory.GetFiles(dir)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-minutes));
    }

    [TestMethod]
    public void ACompileWithAnotherDictionary_StartsOver_SeededFromTheGame()
    {
        WritePair(GameLeaf(), "steamapp_merged_shader_cache", Header, 0x22, 1);
        Age(GameLeaf(), 60);
        WritePair(CompiledLeaf(), "steamapp_merged_shader_cache", Header, 0x33, Enumerable.Range(10, 50).ToArray());

        Assert.AreEqual(Changed, Reason());
        Assert.AreEqual(0x22u, ByLeaf(Seeds())[Leaf]);
    }

    [TestMethod]
    public void TheSameDictionary_OrAFolderTheGameDoesNotHave_IsNoReason()
    {
        WritePair(CompiledLeaf(), "steamapp_merged_shader_cache", Header, 0x33, 1);
        Assert.IsNull(Reason(), "the game has no cache");
        Assert.AreEqual(0x33u, ByLeaf(Seeds())[Leaf], "the previous compile donates there");

        WritePair(GameLeaf(OtherLeaf), "steamapp_merged_shader_cache", Header, 0x22, 2);
        Assert.IsNull(Reason(), "none in that folder");

        WritePair(GameLeaf(), "steamapp_merged_shader_cache", Header, 0x33, 3);
        Assert.IsNull(Reason());
        Assert.IsNull(ProtonRunner.GetGameCacheDictionaryMismatchReason(_game, null));
    }

    [TestMethod]
    public void EachGameFolder_GetsItsOwnSeed()
    {
        WritePair(GameLeaf(), "steamapp_merged_shader_cache", Header, 0x22, 1, 2, 3);
        Age(GameLeaf(), 60);
        WritePair(GameLeaf(OtherLeaf), "steamapp_merged_shader_cache", Header, 0x44, 4);

        ProtonRunner.ApplyNvidiaDictionarySeedsApart(CompiledGl, Seeds());

        Assert.AreEqual(0x22u, DictOf(Path.Combine(CompiledLeaf(), "steamapp_merged_shader_cache.toc")));
        Assert.AreEqual(0x44u, DictOf(Path.Combine(CompiledLeaf(OtherLeaf), "steamapp_merged_shader_cache.toc")));
    }

    [TestMethod]
    public void TheSeed_IsTheActiveDictionary_NotTheLargerSteamFile()
    {
        WritePair(GameLeaf(), "steam_shader_cache", Header, 0x11, Enumerable.Range(10, 50).ToArray());
        WritePair(GameLeaf(), "steamapp_merged_shader_cache", Header, 0x22, 1);

        Assert.AreEqual(0x22u, ByLeaf(Seeds())[Leaf]);
    }

    [TestMethod]
    public void TheSeed_DoesNotTouchAFolderWithAValidPair()
    {
        WritePair(GameLeaf(), "steamapp_merged_shader_cache", Header, 0x22, 1);
        WritePair(CompiledLeaf(), "shaderless_part1", Header, 0x33, 2);
        var before = Directory.GetFiles(CompiledGl, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);

        ProtonRunner.ApplyNvidiaDictionarySeedsApart(CompiledGl, Seeds());

        CollectionAssert.AreEquivalent(before.Keys.ToList(), Directory.GetFiles(CompiledGl, "*", SearchOption.AllDirectories));
        foreach (var (file, bytes) in before) CollectionAssert.AreEqual(bytes, File.ReadAllBytes(file), file);
    }

    [TestMethod]
    public void RefusedAdd_ThenCompileAgainWithTheSeed_IsAcceptedAndRead()
    {
        WritePair(GameLeaf(), "steamapp_merged_shader_cache", Header, 0x22, 1);
        WritePair(CompiledLeaf(), "steamapp_merged_shader_cache", Header, 0x33, 1, 2);
        Assert.AreEqual(CacheApplyStatus.Refused, CompiledCache.Add(_game, Options()).Status);
        Assert.AreEqual(Changed, Reason());

        // what the rebuild does: a clean compiled folder, the seed, then the driver writes with its dictionary
        var seeds = Seeds();
        Directory.Delete(Compiled, recursive: true);
        ProtonRunner.ApplyNvidiaDictionarySeedsApart(CompiledGl, seeds);
        uint seeded = DictOf(Path.Combine(CompiledLeaf(), "steamapp_merged_shader_cache.toc"));
        WritePair(CompiledLeaf(), "shaderless_part1", Header, seeded, 1, 2);

        Assert.IsNull(Reason());
        var result = CompiledCache.Add(_game, Options());
        Assert.AreEqual(CacheApplyStatus.Done, result.Status, result.Message);
        Assert.AreEqual("steamapp_merged_shader_cache;shaderless_part1;steam_shader_cache", RunHook());
    }

    [TestMethod]
    public void Replace_LeavesTheGamesFolder_WhoseCompiledOneHasOnlyTheDictionary()
    {
        WritePair(GameLeaf(), "steamapp_merged_shader_cache", Header, 0x22, 1);
        WritePair(GameLeaf(OtherLeaf), "steamapp_merged_shader_cache", Header, 0x22, 2);
        WritePair(CompiledLeaf(), "steamapp_merged_shader_cache", Header, 0x22, 3);
        WritePair(CompiledLeaf(OtherLeaf), "steamapp_merged_shader_cache", Header, 0x22);
        var before = Snapshot();

        var result = CompiledCache.Replace(_game, Options(yes: true));
        Assert.AreEqual(CacheApplyStatus.Done, result.Status, result.Message);

        var after = Snapshot();
        foreach (var (file, hash) in before.Where(p => p.Key.Contains("cc33"))) Assert.AreEqual(hash, after[file], file);
        CollectionAssert.AreEqual(new[] { 3 }, Ids(GameLeaf())["steamapp_merged_shader_cache"]);
    }

    [TestMethod]
    public void Hook_KeepsAWriteFile_WithAnotherHeader()
    {
        WritePair(GameLeaf(), "steamapp_merged_shader_cache", Header, 0x22, 1);
        WritePair(GameLeaf(), "steamapp_shader_cache0", Header, 0x22, Enumerable.Range(10, 20).ToArray());   // the larger one gives the header
        WritePair(GameLeaf(), "steamapp_shader_cache1", OtherHeader, 0x22, 2);
        var before = Snapshot();

        RunHook();
        var after = Snapshot();
        foreach (var file in before.Keys.Where(f => f.Contains("steamapp_shader_cache1")))
            Assert.AreEqual(before[file], after[file], file);
        Assert.IsFalse(Ids(GameLeaf()).ContainsKey("steamapp_shader_cache0"), "joined");

        RunHook();
        AssertCache(after);
    }

    // ---- items 8 and 9 ----

    [TestMethod]
    public void Hook_TakesTheHeaderFromTheMergedFile_NotFromALargerWriteFile()
    {
        WritePair(GameLeaf(), "steamapp_merged_shader_cache", Header, 0x22, 1);
        WritePair(GameLeaf(), "steamapp_shader_cache0", OtherHeader, 0x22, Enumerable.Range(10, 20).ToArray());
        var before = Snapshot();

        RunHook();
        AssertCache(before);
        RunHook();
        AssertCache(before);
    }

    [TestMethod]
    public void Hook_WithoutSlots_TakesTheHeaderFromTheLargestWriteFile()
    {
        WritePair(GameLeaf(), "steamapp_shader_cache0", Header, 0x22, Enumerable.Range(10, 20).ToArray());
        WritePair(GameLeaf(), "steamapp_shader_cache1", OtherHeader, 0x22, 2);
        var before = Snapshot();

        RunHook();
        var after = Snapshot();
        CollectionAssert.AreEquivalent(Enumerable.Range(10, 20).ToArray(), Ids(GameLeaf())["steamapp_merged_shader_cache"]);
        foreach (var file in before.Keys.Where(f => f.Contains("steamapp_shader_cache1")))
            Assert.AreEqual(before[file], after[file], file);

        RunHook();
        AssertCache(after);
    }

    [TestMethod]
    public void ADictionaryWithoutARecord_IsNoReasonToCompileAgain_AndAddStillRefuses()
    {
        // the game's dictionary 0x22 is only known from a zstd frame: payload size, magic, flags, window, id
        var payload = new byte[20];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4), 0xFD2FB528u);
        payload[8] = 0x03;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(10), 0x22);
        Directory.CreateDirectory(GameLeaf());
        string name = Path.Combine(GameLeaf(), "steamapp_merged_shader_cache");
        File.WriteAllBytes(name + ".bin", [.. Header, .. Record(payload)]);
        File.WriteAllBytes(name + ".toc", [.. Header, .. TocEntry(1, 36, 32, payload.Length)]);
        WritePair(CompiledLeaf(), "steamapp_merged_shader_cache", Header, 0x33, 2);
        Assert.AreEqual(0x22u, ProtonRunner.TryGetNvidiaCacheDictId(name + ".bin", name + ".toc"));
        var before = Snapshot();

        Assert.IsNull(Reason());
        Assert.AreEqual(CacheApplyStatus.Refused, CompiledCache.Add(_game, Options()).Status);
        AssertCache(before);
    }
}
