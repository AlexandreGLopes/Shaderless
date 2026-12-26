using System.Diagnostics;
using Shaderless.Core.Drivers;
using Shaderless.Core.Games;
using Shaderless.Core.Models;
using Shaderless.Core.Pipelines;
using Shaderless.Engine.Planning;

namespace Shaderless.Tests;

/// <summary>Section 6.5: stopping a compile. The "Proton" is a shell script in a temporary folder and every process is
/// one the test started.</summary>
[TestClass]
public class CompileStopTests
{
    const string AppId = "7654321";
    string _root = null!, _data = null!, _proton = null!, _pids = null!;
    GameInfo _game = null!;
    // per test: the running check looks at the real /proc, and tests run in parallel
    readonly string _exe = $"g{Guid.NewGuid():N}.exe";

    [TestInitialize]
    public void Init()
    {
        _root = Directory.CreateTempSubdirectory("shaderless-stop-").FullName;
        _data = Path.Combine(_root, "data");
        Directory.CreateDirectory(_data);
        Shaderless.Core.AppPaths.TestDataDirOverride = _data;

        string install = Path.Combine(_root, "library", "steamapps", "common", "Stop Game");
        Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(install, _exe), "MZ");
        string protonDir = Path.Combine(_root, "proton dir"), compat = Path.Combine(_root, "compat");
        Directory.CreateDirectory(protonDir);
        Directory.CreateDirectory(Path.Combine(compat, "pfx"));
        File.WriteAllText(Path.Combine(compat, "pfx", "system.reg"), "");
        File.WriteAllText(Path.Combine(compat, "config_info"), $"x\n{protonDir}/files/lib\n");

        _pids = Path.Combine(_root, "pids");
        _proton = Path.Combine(protonDir, "proton");
        // like Proton: a child in its own session and an orphan running the staged exe under its Windows name
        File.WriteAllText(_proton, $$"""
            #!/usr/bin/env bash
            [[ $1 == getcompatpath ]] && exit 0
            db="$MESA_SHADER_CACHE_DIR/mesa_shader_cache_sf/e7ba452f/AMD RADV TEST"
            mkdir -p "$db" && cp "{{_root}}"/seed/* "$db"/
            if [[ -f "{{_root}}/hang" ]]; then
              setsid sleep 40 & echo $! >> "{{_pids}}"
              ( env -i bash -c 'echo $$ >> "$2"; exec -a "$1" sleep 40' x "Z:${2//\//\\}" "{{_pids}}" & )
              echo $$ >> "{{_pids}}"
              sleep 0.3
              echo '{"event":"progress","done":1,"total":2,"failed":0}'
              sleep 40
              exit 1
            fi
            echo '{"event":"done","done":2,"total":2,"failed":0}'
            """.Replace("\r", ""));
        File.SetUnixFileMode(_proton, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        CacheApplyTests.WriteDb(Path.Combine(_root, "seed"), 1, 2, 3);

        _game = new(AppId, "Stop Game", GameSource.Steam, install, Path.Combine(install, _exe), Path.Combine(compat, "pfx"),
            null, GameEngine.Unknown, CacheState.NeedsCompilation, 100, 0, null);
    }

    [TestCleanup]
    public void Cleanup()
    {
        foreach (var pid in Pids())
            if (Alive(pid)) try { Process.GetProcessById(pid).Kill(); } catch (ArgumentException) { }
        Shaderless.Core.AppPaths.TestDataDirOverride = null;
        Directory.Delete(_root, true);
    }

    List<int> Pids() => File.Exists(_pids) ? File.ReadAllLines(_pids).Where(l => l.Length > 0).Select(int.Parse).ToList() : [];

    static bool Alive(int pid)
    {
        try
        {
            string stat = File.ReadAllText($"/proc/{pid}/stat");
            return stat[stat.LastIndexOf(')') + 2] != 'Z';
        }
        catch (IOException) { return false; }
    }

    static byte[] Records(params byte[] ids)
    {
        var m = new MemoryStream();
        foreach (var id in ids) PsoDb.Write(m, 'C', new byte[] { id, id, id, id });
        return m.ToArray();
    }

    void AssertAllGone()
    {
        Assert.IsGreaterThanOrEqualTo(3, Pids().Count, "the fake Proton didn't start its processes");
        foreach (var pid in Pids()) Assert.IsFalse(Alive(pid), $"process {pid} is still alive");
    }

    [TestMethod]
    public async Task Cancel_KillsEverythingTheRunStarted_AndPutsTheBatchesBack()
    {
        string work = CompileWork.Dir(AppId);
        Directory.CreateDirectory(work);
        var full = Records(1, 2);
        File.WriteAllBytes(Path.Combine(work, "shaderless.db"), full);
        File.WriteAllText(Path.Combine(_root, "hang"), "");
        // same name as the staged exe, started by someone else: must survive
        using var bystander = Process.Start(new ProcessStartInfo("bash", ["-c", $"exec -a /elsewhere/{_exe} sleep 30"]))!;

        using var cancel = new CancellationTokenSource();
        bool split = false;
        bool ok = await ProtonRunner.RunWarmerAsync(_game, work, e =>
        {
            if (e.Event != "progress") return;
            split = File.Exists(Path.Combine(work, "shaderless.db.full_bak"));
            cancel.CancelAfter(100);
        }, cancel.Token, maxItemsPerBatch: 1, compiledCachePath: CompiledCache.PathFor(AppId));

        try
        {
            Assert.IsFalse(ok);
            Assert.IsTrue(split, "the compile wasn't batched");
            AssertAllGone();
            Assert.IsFalse(bystander.HasExited);
            Assert.IsFalse(Directory.Exists(Path.Combine(work, "_warmer_batches")));
            Assert.IsFalse(File.Exists(Path.Combine(work, "shaderless.db.full_bak")));
            CollectionAssert.AreEqual(full, File.ReadAllBytes(Path.Combine(work, "shaderless.db")));
            Assert.IsFalse(File.Exists(Path.Combine(work, _exe)), "the staged exe is removed");
        }
        finally { bystander.Kill(); }
    }

    [TestMethod]
    public void Leftovers_AreRestored_UnlessACompilerOfThatFolderIsAlive()
    {
        string work = CompileWork.Dir(AppId), proc = Path.Combine(_root, "proc");
        Directory.CreateDirectory(Path.Combine(work, "_warmer_batches", "batch_0"));
        File.WriteAllText(Path.Combine(work, "shaderless.db"), "slice");
        File.WriteAllText(Path.Combine(work, "shaderless.db.full_bak"), "full");
        File.WriteAllText(Path.Combine(work, "shaderless_gen.db.full_bak"), "gen");
        string recording = RecorderManager.RecordingPath(AppId);
        Directory.CreateDirectory(Path.GetDirectoryName(recording)!);
        File.WriteAllText(recording, "recorded");
        Directory.CreateDirectory(Path.Combine(proc, "55"));
        File.WriteAllText(Path.Combine(proc, "55", "cmdline"), "Z:" + work.Replace('/', '\\') + "\\game.exe\0");

        CompileWork.CleanLeftovers(proc);
        Assert.IsTrue(Directory.Exists(Path.Combine(work, "_warmer_batches")));

        Directory.Delete(Path.Combine(proc, "55"), true);
        CompileWork.CleanLeftovers(proc);
        Assert.IsFalse(Directory.Exists(Path.Combine(work, "_warmer_batches")));
        Assert.AreEqual("full", File.ReadAllText(Path.Combine(work, "shaderless.db")));
        Assert.AreEqual("gen", File.ReadAllText(Path.Combine(work, "shaderless_gen.db")));
        Assert.AreEqual("recorded", File.ReadAllText(recording));
    }

    [TestMethod]
    public void Kill_SparesAWineserverThatSomethingElseUses()
    {
        string proc = Path.Combine(_root, "proc"), work = Path.Combine(_root, "w");
        var run = CompilerProcesses.Begin(work, null);
        void Fake(int pid, string argv0, string environment)
        {
            string dir = Path.Combine(proc, pid.ToString());
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "cmdline"), argv0 + "\0");
            File.WriteAllText(Path.Combine(dir, "environ"), environment);
            File.WriteAllText(Path.Combine(dir, "stat"), $"{pid} (x y) S 1 " + string.Join(' ', Enumerable.Repeat("0", 17)) + " 9 0");
        }
        string mine = $"{CompilerProcesses.RunVariable}={run.Id}\0";
        Fake(10, "/proton/wineserver", mine + "WINEPREFIX=/p\0");
        Fake(11, "nightreign.exe", mine + "WINEPREFIX=/p\0");
        Fake(12, "nightreign.exe", "WINEPREFIX=/p\0");
        var killed = new List<int>();
        CompilerProcesses.Kill(run, proc, pid => { killed.Add(pid); Directory.Delete(Path.Combine(proc, pid.ToString()), true); });
        CompilerProcesses.End(run);
        CollectionAssert.AreEqual(new[] { 11 }, killed);
    }

    // ---- through the coordinator ----

    static DriverInfo Info => new(GpuVendor.Amd, "gpu", "Mesa", "1", "", 0, 0, 0, 0, 0, DriverCacheStatus.Healthy, null);

    void Record(params byte[] ids)
    {
        string store = RecorderManager.RecordingPath(AppId);
        Directory.CreateDirectory(Path.GetDirectoryName(store)!);
        // D3D11 shaders with their bytecode: what can be materialized without a game archive
        var m = new MemoryStream();
        foreach (var id in ids)
        {
            byte[] shader = [(byte)'D', (byte)'X', (byte)'B', (byte)'C', id, id, id, id];
            byte[] sha = System.Security.Cryptography.SHA1.HashData(shader);
            var item = new byte[24];
            sha.CopyTo(item, 4);
            PsoDb.WriteBlob(m, Convert.ToHexStringLower(sha), shader);
            PsoDb.Write(m, '1', item);
        }
        File.WriteAllBytes(store, m.ToArray());
    }

    async Task<List<CompilationProgress>> Compile(CancellationTokenSource? cancel = null, int threshold = 200_000,
        Func<LargeCompileRequest, CancellationToken, Task<bool>>? confirm = null, CacheState state = CacheState.NeedsCompilation)
    {
        var coordinator = new ShaderCompilerCoordinator(new GameManager([]), new MesaBackend())
        {
            LargeCompileThreshold = threshold, ConfirmLargeCompile = confirm
        };
        var steps = new List<CompilationProgress>();
        await foreach (var step in coordinator.CompileGameShadersAsync(_game with { State = state }, cancel?.Token ?? default, recordedOnly: true))
        {
            steps.Add(step);
            if (step.ProcessedShaders > 0 && !step.IsComplete) cancel?.CancelAfter(100);
        }
        return steps;
    }

    Dictionary<string, long> Folder(string dir) => Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
        .ToDictionary(f => Path.GetRelativePath(dir, f), f => new FileInfo(f).Length);

    [TestMethod]
    public async Task Compile_GoesToItsOwnFolder_AndTouchesNeitherTheGameNorItsCache()
    {
        Record(1, 2);
        string cache = CompiledCache.GameCachePath(_game);
        CacheApplyTests.WriteDb(Path.Combine(cache, "mesa_shader_cache_sf", "e7ba452f", "AMD RADV TEST"), 1);
        File.WriteAllText(Path.Combine(_game.InstallPath, "start_protected_game.exe"), "MZ eac");
        var cacheBefore = Folder(cache);
        var installBefore = Folder(_game.InstallPath);

        var steps = await Compile();
        var last = steps.Last();

        Assert.IsFalse(last.Failed, last.CurrentAction);
        var percentages = steps.Select(s => s.Percentage).ToList();
        CollectionAssert.AreEqual(percentages.Order().ToList(), percentages, string.Join(' ', percentages));
        Assert.AreEqual(100.0, percentages[^1]);
        Assert.IsTrue(percentages.SkipLast(1).All(p => p <= 99), string.Join(' ', percentages));
        Assert.IsTrue(last.NotApplied, last.CurrentAction);
        StringAssert.Contains(last.CurrentAction, "2 new, 1 already in the game's cache, 0 only in the game's");
        CollectionAssert.AreEqual(cacheBefore.ToList(), Folder(cache).ToList());
        CollectionAssert.AreEqual(installBefore.ToList(), Folder(_game.InstallPath).ToList());
        Assert.IsFalse(File.Exists(Path.Combine(CompiledCache.PathFor(AppId), ShaderCompilerCoordinator.IncompleteMarker)));
    }

    [TestMethod]
    public async Task StoppedCompile_KeepsWhatWasCompiled_AndIsMarkedIncomplete()
    {
        Record(1, 2);
        File.WriteAllText(Path.Combine(_root, "hang"), "");
        using var cancel = new CancellationTokenSource();

        await Assert.ThrowsAsync<OperationCanceledException>(() => Compile(cancel));

        AssertAllGone();
        string compiled = CompiledCache.PathFor(AppId);
        Assert.IsTrue(File.Exists(Path.Combine(compiled, ShaderCompilerCoordinator.IncompleteMarker)));
        Assert.AreEqual(3, FozDb.Read(Path.Combine(compiled, "mesa_shader_cache_sf", "e7ba452f", "AMD RADV TEST")).Count);
        using var free = CompileWork.TryLock(AppId);
        Assert.IsNotNull(free, "the folder's lock was released");
    }

    [TestMethod]
    public async Task VeryLargeRecompile_AsksFirst_AndDecliningCompilesNothing()
    {
        Record(1, 2);
        LargeCompileRequest? asked = null;
        CompileWork.SaveRate(AppId, 0.001);

        var steps = await Compile(threshold: 1, state: CacheState.Cached, confirm: (r, _) => { asked = r; return Task.FromResult(false); });

        Assert.AreEqual(2, asked!.Count);
        StringAssert.Contains(asked.Estimate, "minutes");
        Assert.IsTrue(steps.Last().Stopped, steps.Last().CurrentAction);
        Assert.IsFalse(Directory.Exists(CompiledCache.PathFor(AppId)));

        // a first compile isn't a re-compile, and at the real threshold nothing is asked
        asked = null;
        await Compile(threshold: 1, confirm: (r, _) => { asked = r; return Task.FromResult(false); });
        Assert.IsNull(asked);
    }
}
