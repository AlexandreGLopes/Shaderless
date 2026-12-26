using System.Buffers.Binary;
using System.Reflection;
using Shaderless.Core.Drivers;
using Shaderless.Core.Games;
using Shaderless.Core.Models;
using Shaderless.Core.Pipelines;
using Shaderless.Engine.App;
using Shaderless.Engine.Unreal;

namespace Shaderless.Tests;

/// <summary>Sections 3.3 (Oodle can't be obtained) and 4 (anti-cheat in the UI) of docs/offline-eac-session.md. No network:
/// the Oodle loader is a fake.</summary>
[TestClass]
public class OfflinePhase2Tests
{
    string _root = null!, _data = null!;

    sealed class Clock : TimeProvider
    {
        long _now = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _now;
        public void Advance(TimeSpan by) => _now += by.Ticks;
    }

    sealed class Oodle
    {
        public readonly Clock Clock = new();
        public bool Online, Loaded;
        public int Attempts;
        public Codecs.Loader Loader => _loader ??= new(() =>
        {
            Attempts++;
            if (!Online) throw new InvalidDataException("the Oodle library (test) couldn't be downloaded: offline");
            Loaded = true;
        }, () => Loaded, Clock);
        Codecs.Loader? _loader;
    }

    sealed class Source(GameInfo game) : IGameSource
    {
        public GameSource SourceType => game.Source;
        public Task<IReadOnlyList<GameInfo>> DiscoverGamesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<GameInfo>>([game]);
    }

    sealed class NoCache : IDriverBackend
    {
        public GpuVendor Vendor => GpuVendor.Amd;
        public Task<DriverInfo> GetDriverInfoAsync(CancellationToken cancellationToken = default) => Task.FromResult(new DriverInfo(
            GpuVendor.Amd, "Mock GPU", "RADV", "1.0", "/tmp", 0, 0, 0, 0, 0, DriverCacheStatus.Healthy, null));
        public Task<(long Bytes, int Files, string Path)> GetGameCacheStatsAsync(string gameId, GameSource source, string? prefixPath = null) =>
            Task.FromResult((0L, 0, ""));
        public Task ClearCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ClearGameCacheAsync(string gameId, GameSource source, string? prefixPath = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ClearAllCachesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public string GetRecommendedEnvironmentVariables() => "";
    }

    [TestInitialize]
    public void Init()
    {
        _root = Directory.CreateTempSubdirectory("shaderless-p2-").FullName;
        _data = Path.Combine(_root, "data");
        Directory.CreateDirectory(_data);
        Shaderless.Core.AppPaths.TestDataDirOverride = _data;
    }

    [TestCleanup]
    public void Cleanup()
    {
        Codecs.TestLoader.Value = null;
        Shaderless.Core.AppPaths.TestDataDirOverride = null;
        Directory.Delete(_root, true);
    }

    string Write(string relative, byte[] bytes)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    static GameInfo Info(string id, string install, string exe, GameEngine engine) => new(id, id, GameSource.Steam, install, exe,
        null, null, engine, CacheState.NeedsCompilation, 1000, 0, null);

    bool Cached(string id) => File.Exists(Path.Combine(_data, "scan-readiness.json"))
        && File.ReadAllText(Path.Combine(_data, "scan-readiness.json")).Contains(id, StringComparison.Ordinal);

    /// <summary>An Oodle stream of one uncompressed Kraken block, which CUE4Parse's managed decoder reads too.</summary>
    static byte[] Stored(byte[] raw) => [0xCC, 0x06, .. raw];

    /// <summary>A DXBC container with one DXIL part, a pixel shader's program header.</summary>
    static byte[] PixelShader()
    {
        var c = new byte[52];
        "DXBC"u8.CopyTo(c);
        void U32(int at, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(c.AsSpan(at), v);
        U32(20, 1); U32(24, 52); U32(28, 1); U32(32, 36);
        "DXIL"u8.CopyTo(c.AsSpan(36));
        U32(40, 8); U32(44, 0x60);
        return c;
    }

    /// <summary>Dark Souls: Remastered has loose shader files, so no archive keys: one KRAK .dcx needs Oodle at Detect.</summary>
    GameInfo FromSoftGame(string id)
    {
        var exe = Write("dsr/DarkSoulsRemastered.exe", new byte[70 * 1024]);
        var raw = new byte[4096];
        PixelShader().CopyTo(raw, 0);
        var packed = Stored(raw);
        var dcx = new byte[0x4C + packed.Length];
        "DCX\0"u8.CopyTo(dcx);
        "DCS\0"u8.CopyTo(dcx.AsSpan(0x18));
        BinaryPrimitives.WriteUInt32BigEndian(dcx.AsSpan(0x1C), (uint)raw.Length);
        BinaryPrimitives.WriteUInt32BigEndian(dcx.AsSpan(0x20), (uint)packed.Length);
        "KRAK"u8.CopyTo(dcx.AsSpan(0x28));
        "DCA\0"u8.CopyTo(dcx.AsSpan(0x44));
        packed.CopyTo(dcx, 0x4C);
        Write("dsr/shader/a.shaderbnd.dcx", dcx);
        return Info(id, Path.Combine(_root, "dsr"), exe, GameEngine.FromSoftware);
    }

    [TestMethod]
    public void Oodle_Failure_On_FromSoft_Shows_The_Error_Is_Not_Cached_And_Recovers()
    {
        if (!Codecs.NativeOodle) Assert.Inconclusive("needs AVX2/BMI2");
        var oodle = new Oodle();
        Codecs.TestLoader.Value = oodle.Loader;
        var game = FromSoftGame("oodle_fromsoft");

        var readiness = ShaderCompilerCoordinator.EvaluateReadiness(game, GpuVendor.Amd, 0);
        StringAssert.Contains(readiness.ReadinessNote, "Oodle");
        Assert.IsFalse(Cached(game.Id));

        // Within 5 minutes: no second download, still the error, still nothing cached
        oodle.Online = true;
        oodle.Clock.Advance(TimeSpan.FromMinutes(4.9));
        StringAssert.Contains(ShaderCompilerCoordinator.EvaluateReadiness(game, GpuVendor.Amd, 0).ReadinessNote, "Oodle");
        Assert.AreEqual(1, oodle.Attempts);
        Assert.IsFalse(Cached(game.Id));

        oodle.Clock.Advance(TimeSpan.FromMinutes(0.2));
        var recovered = ShaderCompilerCoordinator.EvaluateReadiness(game, GpuVendor.Amd, 0);
        Assert.AreEqual(2, oodle.Attempts);
        Assert.IsFalse(recovered.ReadinessNote?.Contains("Oodle") == true, recovered.ReadinessNote);
        Assert.IsTrue(Cached(game.Id));
        StringAssert.Contains(File.ReadAllText(Path.Combine(_data, "scan-readiness.json")), "\"EngineFamily\": \"FromSoftware\"");
    }

    [TestMethod]
    public void Oodle_Failure_On_Unreal_Falls_Back_To_Managed_Decoder_And_Is_Not_Cached()
    {
        if (!Codecs.NativeOodle) Assert.Inconclusive("needs AVX2/BMI2");
        var oodle = new Oodle();
        Codecs.TestLoader.Value = oodle.Loader;

        var before = Codecs.FailuresOnThisThread;
        var raw = Enumerable.Range(0, 4096).Select(i => (byte)i).ToArray();
        var decompress = typeof(UnrealReader).GetMethod("Decompress", BindingFlags.NonPublic | BindingFlags.Static)!;
        typeof(UnrealReader).GetMethod("InitCodecs", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null); // doesn't throw
        CollectionAssert.AreEqual(raw, (byte[])decompress.Invoke(null, [Stored(raw), raw.Length])!);
        Assert.AreEqual(before + 1, Codecs.FailuresOnThisThread);

        var exe = Write("ue/Proj/Binaries/Win64/Proj-Win64-Shipping.exe", new byte[70 * 1024]);
        Write("ue/Proj/Content/Paks/a.pak", new byte[8192]);
        Directory.CreateDirectory(Path.Combine(_root, "ue", "Engine"));
        var game = Info("oodle_unreal", Path.Combine(_root, "ue"), exe, GameEngine.UnrealEngine5);

        var readiness = ShaderCompilerCoordinator.EvaluateReadiness(game, GpuVendor.Amd, 0);
        Assert.IsFalse(readiness.ReadinessNote?.Contains("Oodle") == true, readiness.ReadinessNote);
        Assert.IsFalse(Cached(game.Id));
        Assert.AreEqual(1, oodle.Attempts);

        oodle.Online = true;
        oodle.Clock.Advance(TimeSpan.FromMinutes(5));
        ShaderCompilerCoordinator.EvaluateReadiness(game, GpuVendor.Amd, 0);
        Assert.IsTrue(Cached(game.Id));
        StringAssert.Contains(File.ReadAllText(Path.Combine(_data, "scan-readiness.json")), "\"EngineFamily\": \"Unreal\"");
    }

    GameInfo PlainGame(string id)
    {
        var exe = Write($"{id}/Game.exe", new byte[70 * 1024]);
        return Info(id, Path.Combine(_root, id), exe, GameEngine.DirectX12);
    }

    void AddAntiCheat(GameInfo game) => Directory.CreateDirectory(Path.Combine(game.InstallPath, "EasyAntiCheat"));

    [TestMethod]
    public async Task Scan_And_Refresh_Fill_AntiCheat_Only_Where_There_Is_One()
    {
        var clean = PlainGame("clean");
        var guarded = PlainGame("guarded");
        AddAntiCheat(guarded);
        foreach (var (game, expected) in new[] { (clean, (string?)null), (guarded, "EasyAntiCheat") })
        {
            var manager = new GameManager([new Source(game)]);
            var scanned = (await manager.ScanAllGamesAsync(new NoCache())).Single();
            Assert.AreEqual(expected, scanned.AntiCheat);
            Assert.AreEqual(expected, manager.RefreshSingleGameRecorderState(game, GpuVendor.Amd).AntiCheat);
        }
    }

    [TestMethod]
    public void Install_And_TryAutoInstall_Refuse_AntiCheat_Without_Writing()
    {
        var game = PlainGame("refused");
        AddAntiCheat(game);
        var before = Directory.GetFileSystemEntries(game.InstallPath, "*", SearchOption.AllDirectories).Order().ToList();
        StringAssert.Contains(Assert.ThrowsExactly<InvalidOperationException>(() => RecorderManager.Install(game)).Message, "EasyAntiCheat");
        Assert.IsFalse(RecorderManager.TryAutoInstall(game));
        CollectionAssert.AreEqual(before, Directory.GetFileSystemEntries(game.InstallPath, "*", SearchOption.AllDirectories).Order().ToList());
    }

    [TestMethod]
    public void Recorder_Installed_Before_AntiCheat_Can_Still_Be_Turned_Off()
    {
        var game = PlainGame("installed");
        RecorderManager.Install(game);
        AddAntiCheat(game);
        var manager = new GameManager([new Source(game)]);
        var on = manager.RefreshSingleGameRecorderState(game, GpuVendor.Amd);
        Assert.IsTrue(on.RecorderInstalled);
        Assert.AreEqual("EasyAntiCheat", on.AntiCheat);
        RecorderManager.Uninstall(on);
        Assert.IsFalse(manager.RefreshSingleGameRecorderState(on, GpuVendor.Amd).RecorderInstalled);
        Assert.IsFalse(File.Exists(Path.Combine(game.InstallPath, "d3d12.dll")));
    }
}
