using System.Diagnostics;
using Shaderless.Core.Drivers;
using Shaderless.Core.Games;
using Shaderless.Core.Models;
using Shaderless.Core.Pipelines;
using Shaderless.Engine.Planning;

namespace Shaderless.Tests;

/// <summary>Sections 5.2, 5.3, 5.7 and part of 5.8 of docs/offline-eac-session.md. Everything is in temporary folders,
/// with a fake /proc; the session is assembled here because nothing in the app can create one yet.</summary>
[TestClass]
public class OfflinePhase3CleanupTests
{
    const string AppId = "2622380";
    const string Nonce = "0123456789abcdef0123456789abcdef";

    string _root = null!, _data = null!;

    [TestInitialize]
    public void Init()
    {
        _root = Directory.CreateTempSubdirectory("shaderless-p3-").FullName;
        _data = Path.Combine(_root, "data");
        Directory.CreateDirectory(_data);
        Shaderless.Core.AppPaths.TestDataDirOverride = _data;
    }

    [TestCleanup]
    public void Cleanup()
    {
        Shaderless.Core.AppPaths.TestDataDirOverride = null;
        Directory.Delete(_root, true);
    }

    sealed class Interrupted : Exception;

    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.Ticks;
    }

    /// <summary>A Nightreign-like install, its session state and a fake /proc.</summary>
    sealed class Fixture
    {
        public readonly string Root, Install, ExeDir, Proc;
        public readonly IReadOnlyList<OfflineFileEntry> Original;
        public readonly Clock Clock = new();
        public readonly List<string> Steps = [];
        public readonly Dictionary<string, byte[]> Session = [];
        public readonly Dictionary<string, string> Hashes = [];

        public Fixture(string root)
        {
            Root = root;
            var steamapps = Path.Combine(root, "steamapps");
            Install = Path.Combine(steamapps, "common", "ELDEN RING NIGHTREIGN");
            ExeDir = Path.Combine(Install, "Game");
            Proc = Path.Combine(root, "proc");
            Write(Path.Combine(ExeDir, "nightreign.exe"), "MZ game"u8.ToArray());
            Write(Path.Combine(ExeDir, "start_protected_game.exe"), "MZ eac"u8.ToArray());
            Write(Path.Combine(ExeDir, "oo2core.dll"), "MZ oodle"u8.ToArray());
            Write(Path.Combine(ExeDir, "EasyAntiCheat", "settings.json"), "{}"u8.ToArray());
            Write(Path.Combine(Install, ".sentry-native", "run"), "1"u8.ToArray());
            SetBuild("100");
            Process(1, "/sbin/init");
            Original = OfflineSnapshot.Take(Install);

            var dll = "MZ recorder by hash"u8.ToArray();
            Session["d3d12.dll"] = dll;
            Hashes["d3d12.dll"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(dll));
            Session["dxgi.dll"] = "MZ .. Shaderless_StartWarm .."u8.ToArray();   // recognized as our proxy by its content
            Session[OfflineSessionNames.Temp("d3d12.dll", Nonce)] = "MZ trunc"u8.ToArray();
            Session["shaderless.ini"] = "[shaderless]"u8.ToArray();
            Session["shaderless.armed"] = "[shaderless]"u8.ToArray();
            Session["shaderless.keys"] = [1, 2, 3];
            Session["shaderless.db"] = Records(1, 2, 3);
            Session["shaderless.log"] = "loaded"u8.ToArray();
            Session["shaderless_creates.csv"] = "a,b"u8.ToArray();
        }

        public static void Write(string path, byte[] bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }

        public static byte[] Records(params byte[] ids)
        {
            var m = new MemoryStream();
            foreach (var id in ids) PsoDb.Write(m, 'C', new byte[] { id, id, id, id });
            return m.ToArray();
        }

        public void SetBuild(string build) => File.WriteAllText(
            Path.Combine(Root, "steamapps", $"appmanifest_{AppId}.acf"), $"\"AppState\"\n{{\n\t\"buildid\"\t\t\"{build}\"\n}}");

        public string In(string name) => Path.Combine(ExeDir, name);

        public void Process(int pid, params string[] argv) =>
            Write(Path.Combine(Proc, pid.ToString(), "cmdline"), System.Text.Encoding.UTF8.GetBytes(string.Join('\0', argv) + '\0'));

        public OfflineJournal Journal(string state = OfflineSessionState.Running) => new()
        {
            State = state, Nonce = Nonce, InstallPath = Install, ExeDir = ExeDir, BuildId = "100",
            Original = Original, Created = [.. Session.Keys], Hashes = Hashes,
        };

        public void WriteJournal(OfflineJournal? journal = null) => OfflineSessionStore.WriteJournal(AppId, journal ?? Journal());

        public void Start()
        {
            WriteJournal();
            foreach (var (name, bytes) in Session) Write(In(name), bytes);
        }

        public OfflineCleanupOptions Options(Action<string>? checkpoint = null) => new()
        {
            ProcRoot = Proc, Clock = Clock, Delay = by => Clock.Now += by,
            Checkpoint = step => { Steps.Add(step); checkpoint?.Invoke(step); },
        };

        public OfflineCleanupResult Clean(Action<string>? checkpoint = null) => OfflineCleanup.Clean(AppId, Options(checkpoint));

        public string[] Kept(string extension) => Directory.Exists(OfflineSessionStore.SessionFilesDir(AppId))
            ? Directory.GetFiles(OfflineSessionStore.SessionFilesDir(AppId), "*." + extension) : [];

        public static int Count(string path) => File.Exists(path) ? PsoDb.Read(path).Count() : 0;

        public void AssertRestored()
        {
            CollectionAssert.AreEquivalent(Original.ToArray(), OfflineSnapshot.Take(Install).ToArray());
            Assert.IsFalse(OfflineSessionStore.HasJournal(AppId));
        }

        public GameInfo Game() => new(AppId, "ELDEN RING NIGHTREIGN", GameSource.Steam, Install, In("nightreign.exe"),
            null, null, GameEngine.FromSoftware, CacheState.NeedsCompilation, 0, 0, null);
    }

    Fixture New(string? name = null)
    {
        // every fixture gets its own data folder too
        var root = Path.Combine(_root, name ?? "f");
        Directory.CreateDirectory(Path.Combine(root, "data"));
        Shaderless.Core.AppPaths.TestDataDirOverride = Path.Combine(root, "data");
        return new Fixture(root);
    }

    static string Text(OfflineCleanupResult r) => $"{r.Status}: {string.Join(" | ", r.Messages)}";

    static void AssertStatus(OfflineCleanupStatus expected, OfflineCleanupResult r) => Assert.AreEqual(expected, r.Status, Text(r));

    // ---- the whole cleanup and interruptions ----

    [TestMethod]
    public void Catalog_HasOnlyTheTwoTestedGames()
    {
        CollectionAssert.AreEqual(new[] { "1245620", "1501750", "2622380" }, OfflineEacCatalog.All.Select(g => g.AppId).ToArray());
        Assert.AreEqual("LOTF2/Binaries/Win64", OfflineEacCatalog.Find("1501750")!.ExeRelativeDir);
        Assert.AreEqual("LOTF2-Win64-Shipping.exe", OfflineEacCatalog.Find("1501750")!.ExeName);
        Assert.AreEqual("nightreign.exe", OfflineEacCatalog.Find(AppId)!.ExeName);
    }

    [TestMethod]
    public void Cleanup_RestoresTheFolder_ImportsAndKeepsTheLog_AndIsIdempotent()
    {
        var f = New();
        f.Start();
        AssertStatus(OfflineCleanupStatus.Cleaned, f.Clean());
        f.AssertRestored();
        Assert.AreEqual(3, Fixture.Count(RecorderManager.RecordingPath(AppId)));
        Assert.AreEqual(1, f.Kept("log").Length);
        Assert.AreEqual(0, f.Kept("db").Length);
        var deleted = f.Steps.Where(s => s.StartsWith("deleted:")).Select(s => s[8..]).Take(4).ToArray();
        CollectionAssert.AreEqual(new[] { "d3d12.dll", "dxgi.dll", "shaderless.armed", "shaderless.ini" }, deleted);
        AssertStatus(OfflineCleanupStatus.Nothing, f.Clean());
    }

    [TestMethod]
    [DataRow("whole")]
    [DataRow("torn")]
    [DataRow("import-fails")]
    public void Cleanup_InterruptedAfterEveryStep_ThenRepeated(string recording)
    {
        Fixture Arrange(string name)
        {
            var f = New(name);
            if (recording == "torn") f.Session["shaderless.db"] = [.. Fixture.Records(1, 2, 3), (byte)'C', 200, 0];
            f.Start();
            return f;
        }
        Action<string> Fault(Action<string>? then = null) => step =>
        {
            if (recording == "import-fails" && step == "fault:import") throw new IOException("test: import");
            then?.Invoke(step);
        };

        var dry = Arrange("dry");
        AssertStatus(OfflineCleanupStatus.Cleaned, dry.Clean(Fault()));
        var steps = dry.Steps.Where(s => !s.StartsWith("fault:")).ToList();
        Assert.IsTrue(steps.Count > 10, string.Join(",", steps));

        for (int i = 0; i < steps.Count; i++)
        {
            var f = Arrange("s" + i);
            int seen = 0;
            Assert.ThrowsExactly<Interrupted>(() => f.Clean(Fault(step =>
            {
                if (!step.StartsWith("fault:") && seen++ == i) throw new Interrupted();
            })), steps[i]);

            // at no point is the recording only in memory
            int inbox = File.Exists(f.In("shaderless.db")) ? Fixture.Count(f.In("shaderless.db")) : 0;
            int stored = Fixture.Count(RecorderManager.RecordingPath(AppId));
            int kept = f.Kept("db").Sum(Fixture.Count);
            Assert.AreEqual(3, Math.Max(inbox, Math.Max(stored, kept)), $"lost after {steps[i]}");

            var again = f.Clean(Fault());
            Assert.IsFalse(again.Pending, $"after {steps[i]}: {Text(again)}");
            f.AssertRestored();
            Assert.AreEqual(recording == "import-fails" ? 0 : 3, Fixture.Count(RecorderManager.RecordingPath(AppId)), steps[i]);
            Assert.AreEqual(recording == "whole" ? 0 : 1, f.Kept("db").Length, steps[i]);
            Assert.AreEqual(1, f.Kept("log").Length, steps[i]);
        }
    }

    [TestMethod]
    public void Cleanup_AfterAPreparationInterruptedAtEveryPoint()
    {
        int files = New("count").Session.Count;
        for (int written = 0; written <= files; written++)
            foreach (bool truncatedTemp in new[] { false, true })
            {
                var f = New($"p{written}-{truncatedTemp}");
                f.WriteJournal(f.Journal(OfflineSessionState.Preparing));   // the journal comes first
                foreach (var (name, bytes) in f.Session.Take(written)) Fixture.Write(f.In(name), bytes);
                if (truncatedTemp && written < files)
                {
                    var next = f.Session.Keys.ElementAt(written);
                    // a temporary file of the next name, cut short: the journal listed it before it existed
                    var temp = next.Contains(Nonce) ? next : OfflineSessionNames.Temp(next, Nonce);
                    f.WriteJournal(f.Journal(OfflineSessionState.Preparing) with { Created = [.. f.Session.Keys, temp] });
                    Fixture.Write(f.In(temp), [77]);
                }
                var result = f.Clean();
                Assert.IsFalse(result.Pending, $"{written} files, temp {truncatedTemp}: {Text(result)}");
                f.AssertRestored();
            }
    }

    [TestMethod]
    public void Cleanup_NamesAreMatchedIgnoringCase()
    {
        var f = New();
        f.WriteJournal();
        foreach (var (name, bytes) in f.Session) Fixture.Write(f.In(name.ToUpperInvariant()), bytes);
        AssertStatus(OfflineCleanupStatus.Cleaned, f.Clean());
        f.AssertRestored();
        Assert.AreEqual(3, Fixture.Count(RecorderManager.RecordingPath(AppId)));
    }

    // ---- what is never deleted ----

    [TestMethod]
    [DataRow("d3d12.dll")]
    [DataRow("dxgi.dll")]
    public void ThirdPartyDll_IsKeptReportedAndBlocks(string name)
    {
        var f = New();
        f.Start();
        File.WriteAllText(f.In(name), "MZ somebody else's mod");
        var result = f.Clean();
        AssertStatus(OfflineCleanupStatus.Blocked, result);
        CollectionAssert.AreEqual(new[] { name }, result.Remaining.ToArray());
        Assert.AreEqual("MZ somebody else's mod", File.ReadAllText(f.In(name)));
        Assert.IsFalse(File.Exists(f.In("shaderless.armed")), "the rest still leaves");
        Assert.IsTrue(OfflineSessionStore.HasJournal(AppId));
        File.Delete(f.In(name));
        AssertStatus(OfflineCleanupStatus.Cleaned, f.Clean());
        f.AssertRestored();
    }

    [TestMethod]
    public void AListedNameThatIsNeitherOursByNameNorAProxyDll_IsNeverDeleted()
    {
        var f = New();
        f.Start();
        f.WriteJournal(f.Journal() with { Created = [.. f.Session.Keys, "nightreign.exe"] });
        var result = f.Clean();
        AssertStatus(OfflineCleanupStatus.Blocked, result);
        Assert.IsTrue(File.Exists(f.In("nightreign.exe")));
    }

    [TestMethod]
    public void SymbolicLinks_AreNeverFollowed()
    {
        var f = New();
        f.Start();
        var outside = Path.Combine(_root, "outside");
        Fixture.Write(Path.Combine(outside, "ours.dll"), f.Session["dxgi.dll"]);
        Fixture.Write(Path.Combine(outside, "settings.ini"), [5]);
        foreach (var name in new[] { "d3d12.dll", "shaderless.ini", "shaderless.db" }) File.Delete(f.In(name));
        File.CreateSymbolicLink(f.In("d3d12.dll"), Path.Combine(outside, "ours.dll"));
        File.CreateSymbolicLink(f.In("shaderless.ini"), Path.Combine(outside, "settings.ini"));
        File.CreateSymbolicLink(f.In("shaderless.db"), Path.Combine(outside, "settings.ini"));
        Directory.CreateSymbolicLink(Path.Combine(f.Install, "linked"), outside);

        CollectionAssert.DoesNotContain(OfflineSnapshot.Take(f.Install).Select(e => e.Path).ToArray(), "linked/ours.dll");
        var result = f.Clean();
        AssertStatus(OfflineCleanupStatus.Blocked, result);
        CollectionAssert.AreEqual(new[] { "d3d12.dll" }, result.Remaining.ToArray(), "a linked DLL is not confirmed by following it");
        Assert.IsFalse(File.Exists(f.In("shaderless.ini")));
        Assert.AreEqual(2, Directory.GetFiles(outside).Length);
        CollectionAssert.AreEqual(new byte[] { 5 }, File.ReadAllBytes(Path.Combine(outside, "settings.ini")));
    }

    [TestMethod]
    public void ExeFolderBehindASymbolicLink_IsLeftAlone()
    {
        var f = New();
        f.Start();
        var moved = Path.Combine(_root, "elsewhere");
        Directory.Move(f.ExeDir, moved);
        Directory.CreateSymbolicLink(f.ExeDir, moved);
        AssertStatus(OfflineCleanupStatus.Unavailable, f.Clean());
        Assert.IsTrue(File.Exists(Path.Combine(moved, "d3d12.dll")));
    }

    [TestMethod]
    [DataRow("truncated")]
    [DataRow("empty-object")]
    [DataRow("no-version")]
    [DataRow("future-version")]
    [DataRow("unknown-state")]
    [DataRow("bad-nonce")]
    [DataRow("missing-created")]
    [DataRow("name-with-path")]
    [DataRow("name-dotdot")]
    [DataRow("hash-with-path")]
    [DataRow("exedir-outside")]
    [DataRow("exedir-not-catalog")]
    [DataRow("exedir-dotdot")]
    [DataRow("original-escapes")]
    public void UnusableJournal_BlocksAndDeletesNothing(string kind)
    {
        var f = New();
        f.Start();
        var j = f.Journal();
        var outside = Path.Combine(_root, "victim", "shaderless.ini");
        Fixture.Write(outside, [9]);
        var path = OfflineSessionStore.JournalPath(AppId);
        void Edit(Func<string, string> change) => File.WriteAllText(path, change(File.ReadAllText(path)));
        switch (kind)
        {
            case "truncated": Edit(t => t[..(t.Length / 2)]); break;
            case "empty-object": File.WriteAllText(path, "{}"); break;
            case "no-version": Edit(t => t.Replace("\"version\"", "\"other\"")); break;
            case "future-version": f.WriteJournal(j with { Version = 2 }); break;
            case "unknown-state": f.WriteJournal(j with { State = "Paused" }); break;
            case "bad-nonce": f.WriteJournal(j with { Nonce = "" }); break;
            case "missing-created": Edit(t => t.Replace("\"created\"", "\"createdX\"")); break;
            case "name-with-path": f.WriteJournal(j with { Created = ["d3d12.dll", "../../victim/shaderless.ini"] }); break;
            case "name-dotdot": f.WriteJournal(j with { Created = [".."] }); break;
            case "hash-with-path": f.WriteJournal(j with { Hashes = new Dictionary<string, string> { ["a\\b"] = "00" } }); break;
            case "exedir-outside": f.WriteJournal(j with { ExeDir = Path.GetDirectoryName(outside)! }); break;
            case "exedir-not-catalog": f.WriteJournal(j with { ExeDir = Path.Combine(f.Install, ".sentry-native") }); break;
            case "exedir-dotdot": f.WriteJournal(j with { ExeDir = f.Install + "/Game/../Game" }); break;
            case "original-escapes": f.WriteJournal(j with { Original = [new("../x", 1, 1)] }); break;
        }
        var before = OfflineSnapshot.Take(f.Install);
        var result = f.Clean();
        AssertStatus(OfflineCleanupStatus.CorruptJournal, result);
        CollectionAssert.AreEquivalent(before.ToArray(), OfflineSnapshot.Take(f.Install).ToArray());
        Assert.IsTrue(File.Exists(outside));
        Assert.IsTrue(File.Exists(path));
        Assert.IsNotNull(OfflineSessionGuard.BlockReason(f.Game()));
        Assert.IsTrue(OfflineSessionGuard.IsBlockedFolder(f.ExeDir));
    }

    [TestMethod]
    public void UnavailableFolder_StaysPending()
    {
        var f = New();
        f.Start();
        Directory.Move(f.Install, f.Install + ".unmounted");
        AssertStatus(OfflineCleanupStatus.Unavailable, f.Clean());
        Assert.IsTrue(OfflineSessionStore.HasJournal(AppId));
        Directory.Move(f.Install + ".unmounted", f.Install);
        Directory.Move(f.ExeDir, f.ExeDir + ".gone");
        AssertStatus(OfflineCleanupStatus.Unavailable, f.Clean());
        Directory.Move(f.ExeDir + ".gone", f.ExeDir);
        File.SetUnixFileMode(Path.Combine(f.Install, ".sentry-native"), UnixFileMode.None);
        try
        {
            AssertStatus(OfflineCleanupStatus.Unavailable, f.Clean());
            Assert.IsTrue(OfflineSessionStore.HasJournal(AppId), "a partial listing is never compared");
        }
        finally { File.SetUnixFileMode(Path.Combine(f.Install, ".sentry-native"), (UnixFileMode)0b111_101_101); }
        AssertStatus(OfflineCleanupStatus.Cleaned, f.Clean());
        f.AssertRestored();
    }

    // ---- lock ----

    [TestMethod]
    public void Lock_HeldByAnotherProcess_Waits()
    {
        var f = New();
        f.Start();
        var psi = new ProcessStartInfo("flock") { RedirectStandardOutput = true, RedirectStandardInput = true };
        foreach (var a in new[] { "-x", OfflineSessionStore.LockPath(AppId), "sh", "-c", "echo held; read x" }) psi.ArgumentList.Add(a);
        using var other = Process.Start(psi)!;
        try
        {
            Assert.AreEqual("held", other.StandardOutput.ReadLine());
            var result = f.Clean();
            AssertStatus(OfflineCleanupStatus.Busy, result);
            Assert.IsTrue(File.Exists(f.In("d3d12.dll")));
        }
        finally
        {
            other.StandardInput.WriteLine();
            other.WaitForExit(5000);
        }
        AssertStatus(OfflineCleanupStatus.Cleaned, f.Clean());
    }

    [TestMethod]
    public void Lock_IsExclusive_AndAlsoSeenByFlock()
    {
        var f = New();
        f.Start();
        using (OfflineSessionStore.TryLock(AppId, TimeSpan.Zero))
        {
            Assert.IsNull(OfflineSessionStore.TryLock(AppId, TimeSpan.Zero));
            using var other = Process.Start("flock", ["-n", "-x", OfflineSessionStore.LockPath(AppId), "true"]);
            other.WaitForExit(5000);
            Assert.AreEqual(1, other.ExitCode);
        }
        using var free = OfflineSessionStore.TryLock(AppId, TimeSpan.Zero);
        Assert.IsNotNull(free);
    }

    // ---- is the game running ----

    [TestMethod]
    [DataRow(@"Z:\games\ELDEN RING NIGHTREIGN\Game\NightReign.exe")]
    [DataRow("/games/Game/nightreign.exe")]
    [DataRow("nightreign.exe")]
    public void RunningGame_ByArgv0_IsNotTouched(string argv0)
    {
        var f = New();
        f.Start();
        f.Process(100, argv0);
        var result = f.Clean();
        AssertStatus(OfflineCleanupStatus.GameActive, result);
        foreach (var name in f.Session.Keys) Assert.IsTrue(File.Exists(f.In(name)), name);
        Assert.IsTrue(f.Clock.Now >= new Clock().Now + TimeSpan.FromSeconds(30), "waited for Wine");
    }

    [TestMethod]
    public void WrapperArguments_DoNotCountAsTheGame()
    {
        var f = New();
        f.Start();
        f.Process(100, "/bin/bash", "/data/bin/steam-launch.sh", "proton", "waitforexitandrun",
            f.In("start_protected_game.exe"), f.In("nightreign.exe"));
        f.Process(101, "python3", "proton", f.In("start_protected_game.exe"));
        AssertStatus(OfflineCleanupStatus.Cleaned, f.Clean());
        Assert.AreEqual(new Clock().Now, f.Clock.Now);
    }

    [TestMethod]
    public void MappedRecorder_CountsAsRunning_AndTheGameExitingDuringTheWaitLetsItFinish()
    {
        var f = New();
        f.Start();
        f.Process(100, "C:\\windows\\system32\\winedevice.exe");
        var maps = Path.Combine(f.Proc, "100", "maps");
        File.WriteAllText(maps, $"7f00-7f01 r-xp 00000000 08:01 424242                     {f.In("d3d12.dll")}\n");
        AssertStatus(OfflineCleanupStatus.GameActive, f.Clean());
        Assert.IsTrue(File.Exists(f.In("d3d12.dll")));

        int delays = 0;
        var result = OfflineCleanup.Clean(AppId, f.Options() with
        {
            Delay = by => { f.Clock.Now += by; if (++delays == 3) File.Delete(maps); },
        });
        AssertStatus(OfflineCleanupStatus.Cleaned, result);
        Assert.AreEqual(3, delays);
    }

    [TestMethod]
    [DataRow("no-proc")]
    [DataRow("empty-proc")]
    [DataRow("cmdline-unreadable")]
    [DataRow("wine-maps-unreadable")]
    public void WhenItCannotBeTold_TheGameIsRunning(string kind)
    {
        var f = New();
        f.Start();
        var proc = f.Proc;
        if (kind == "no-proc") proc = Path.Combine(_root, "absent");
        if (kind == "empty-proc") Directory.CreateDirectory(proc = Path.Combine(_root, "empty"));
        if (kind == "cmdline-unreadable") Directory.CreateDirectory(Path.Combine(proc, "100", "cmdline"));
        if (kind == "wine-maps-unreadable") { f.Process(100, "/usr/bin/wine64-preloader"); Directory.CreateDirectory(Path.Combine(proc, "100", "maps")); }
        AssertStatus(OfflineCleanupStatus.GameActive, OfflineCleanup.Clean(AppId, f.Options() with { ProcRoot = proc, Wait = TimeSpan.Zero }));
        Assert.IsTrue(File.Exists(f.In("d3d12.dll")));
    }

    [TestMethod]
    public void UnreadableMapsOfAnUnrelatedProcess_DoNotBlock()
    {
        var f = New();
        f.Start();
        f.Process(100, "/usr/bin/ssh-agent");
        Directory.CreateDirectory(Path.Combine(f.Proc, "100", "maps"));
        AssertStatus(OfflineCleanupStatus.Cleaned, f.Clean());
    }

    [TestMethod]
    public void RecordingStillOpen_DllsLeaveAndTheRecordingWaits()
    {
        var f = New();
        f.Start();
        var fd = Path.Combine(f.Proc, "100", "fd");
        f.Process(100, "/usr/bin/wineserver");
        Directory.CreateDirectory(fd);
        File.CreateSymbolicLink(Path.Combine(fd, "3"), f.In("shaderless.db"));
        var result = f.Clean();
        AssertStatus(OfflineCleanupStatus.Blocked, result);
        CollectionAssert.AreEqual(new[] { "shaderless.db" }, result.Remaining.ToArray());
        Assert.IsFalse(File.Exists(f.In("d3d12.dll")));
        Assert.IsFalse(File.Exists(f.In("dxgi.dll")));
        File.Delete(Path.Combine(fd, "3"));
        AssertStatus(OfflineCleanupStatus.Cleaned, f.Clean());
        f.AssertRestored();
    }

    // ---- the recording ----

    [TestMethod]
    public void ImportIntoADamagedCopyFails_TheRecordingMovesToTheDataFolder()
    {
        var f = New();
        f.Start();
        var store = RecorderManager.RecordingPath(AppId);
        Fixture.Write(store, [0, .. "SCSKREC"u8, 9, 0, 0, 0, 0, 0, 0, 0, 0]);   // a compact recording of an unknown version
        var result = f.Clean();
        AssertStatus(OfflineCleanupStatus.Cleaned, result);
        f.AssertRestored();
        CollectionAssert.AreEqual(f.Session["shaderless.db"], File.ReadAllBytes(f.Kept("db").Single()));
        StringAssert.Contains(Text(result), f.Kept("db").Single());
    }

    [TestMethod]
    public void WhenTheRecordingCanBeNeitherImportedNorMoved_ItStays_ButTheDllsAreOut()
    {
        var f = New();
        f.Start();
        var result = f.Clean(step => { if (step is "fault:import" or "fault:copy") throw new IOException("No space left on device"); });
        AssertStatus(OfflineCleanupStatus.Blocked, result);
        CollectionAssert.AreEquivalent(new[] { "shaderless.db", "shaderless.log" }, result.Remaining.ToArray());
        Assert.IsFalse(File.Exists(f.In("d3d12.dll")));
        Assert.IsFalse(File.Exists(f.In("dxgi.dll")));
        CollectionAssert.AreEqual(f.Session["shaderless.db"], File.ReadAllBytes(f.In("shaderless.db")));
        Assert.AreEqual(0, f.Kept("tmp").Length);
        AssertStatus(OfflineCleanupStatus.Cleaned, f.Clean());
        f.AssertRestored();
        Assert.AreEqual(3, Fixture.Count(RecorderManager.RecordingPath(AppId)));
    }

    // ---- comparison with the original ----

    [TestMethod]
    public void OtherFilesChanging_DoNotBlock()
    {
        var f = New();
        f.Start();
        File.WriteAllText(Path.Combine(f.Install, ".sentry-native", "run"), "changed");
        File.WriteAllText(f.In("vkd3d-proton.cache.write"), "x");
        File.Delete(f.In("EasyAntiCheat/settings.json"));
        var result = f.Clean();
        AssertStatus(OfflineCleanupStatus.Cleaned, result);
        StringAssert.Contains(Text(result), "vkd3d-proton.cache.write");
        StringAssert.Contains(Text(result), "settings.json");
    }

    [TestMethod]
    [DataRow("new.dll", false)]
    [DataRow("new.ASI", false)]
    [DataRow("new.sys", false)]
    [DataRow("new.exe", false)]
    [DataRow("oo2core.dll", true)]
    [DataRow("nightreign.exe", true)]
    public void NewOrChangedProgramFile_Blocks_UnlessSteamUpdatedTheGame(string name, bool preexisting)
    {
        var f = New();
        f.Start();
        Assert.AreEqual(preexisting, File.Exists(f.In(name)));
        File.WriteAllText(f.In(name), "not what was there");
        var result = f.Clean();
        AssertStatus(OfflineCleanupStatus.Blocked, result);
        CollectionAssert.AreEqual(new[] { "Game/" + name }, result.Remaining.ToArray());
        foreach (var ours in f.Session.Keys) Assert.IsFalse(File.Exists(f.In(ours)), ours);
        Assert.IsTrue(OfflineSessionStore.HasJournal(AppId));

        f.SetBuild("101");
        AssertStatus(OfflineCleanupStatus.Cleaned, f.Clean());
        Assert.IsTrue(File.Exists(f.In(name)), "never deleted");
    }

    // ---- request ----

    [TestMethod]
    public void Request_IsReadAndExpiresAfter120Seconds_AndOnlyAnExpiredOneIsRemoved()
    {
        var f = New();
        var request = new OfflineRequest(AppId, AppId, f.Install, null, "/opt/shaderless-cli", f.Clock.Now);
        Directory.CreateDirectory(OfflineSessionStore.StateDir(AppId));
        File.WriteAllText(OfflineSessionStore.RequestPath(AppId),
            System.Text.Json.JsonSerializer.Serialize(request, System.Text.Json.JsonSerializerOptions.Web));
        Assert.AreEqual(request, OfflineSessionStore.ReadRequest(AppId));

        f.Clock.Now += TimeSpan.FromSeconds(120);
        Assert.IsFalse(request.IsExpired(f.Clock));
        AssertStatus(OfflineCleanupStatus.Nothing, f.Clean());
        Assert.IsTrue(File.Exists(OfflineSessionStore.RequestPath(AppId)));
        f.Clock.Now += TimeSpan.FromSeconds(1);
        Assert.IsTrue(request.IsExpired(f.Clock));
        AssertStatus(OfflineCleanupStatus.Nothing, f.Clean());
        Assert.IsFalse(File.Exists(OfflineSessionStore.RequestPath(AppId)));
        Assert.IsTrue((request with { CreatedAt = f.Clock.Now.AddMinutes(1) }).IsExpired(f.Clock));
    }

    // ---- integration (5.8) ----

    [TestMethod]
    public void PendingSession_NothingElseTouchesTheFolder_NorLaunchesNorCompiles()
    {
        var f = New();
        f.Start();
        File.WriteAllText(f.In("scskiller.log"), "legacy");
        var game = f.Game();
        var before = OfflineSnapshot.Take(f.Install);

        Assert.AreEqual(0, RecorderManager.Import(game, _ => false));
        Assert.ThrowsExactly<InvalidOperationException>(() => RecorderManager.Install(game));
        Assert.ThrowsExactly<InvalidOperationException>(() => RecorderManager.Uninstall(game));
        Assert.IsFalse(RecorderManager.TryAutoInstall(game));
        RecorderManager.MigrateLegacyFiles(f.ExeDir);
        RecorderManager.ClearWarmedKeys(game.Id, game);
        CollectionAssert.AreEquivalent(before.ToArray(), OfflineSnapshot.Take(f.Install).ToArray());

        var launch = GameLauncher.Launch(game, procRoot: f.Proc, commandExists: _ => true,
            processStarter: _ => throw new AssertFailedException("launched"));
        Assert.IsFalse(launch.Ok);
        StringAssert.Contains(launch.Message, "offline-cleanup " + AppId);
        // the same folder added under another source is blocked too
        Assert.IsNotNull(OfflineSessionGuard.BlockReason(game with { Id = "manual_x", Source = GameSource.Manual }));
        Assert.IsNull(OfflineSessionGuard.BlockReason(game with
        {
            Id = "10", InstallPath = _root + "/none", ExecutablePath = _root + "/none/a.exe",
        }));
    }

    [TestMethod]
    public async Task PendingSession_CompileRefuses()
    {
        var f = New();
        f.Start();
        var coordinator = new ShaderCompilerCoordinator(new GameManager([]), new NoDriver());
        var progress = new List<CompilationProgress>();
        await foreach (var p in coordinator.CompileGameShadersAsync(f.Game())) progress.Add(p);
        Assert.IsTrue(progress[^1].Failed);
        StringAssert.Contains(progress[^1].ErrorMessage!, "offline session");
        Assert.IsFalse(Directory.Exists(Path.Combine(RecorderManager.DataDir, "work", AppId)));
    }

    [TestMethod]
    public async Task Scan_CleansPendingSessions()
    {
        var f = New();
        f.Start();
        await new GameManager([]).ScanAllGamesAsync(new NoDriver());
        f.AssertRestored();
    }

    [TestMethod]
    public void WithoutAJournal_NothingIsBlocked()
    {
        var f = New();
        Assert.IsNull(OfflineSessionGuard.BlockReason(f.Game()));
        Assert.IsFalse(OfflineSessionGuard.IsBlockedFolder(f.ExeDir));
        Assert.AreEqual(0, OfflineCleanup.TryCleanAll().Count);
        Assert.IsFalse(Directory.Exists(OfflineSessionStore.Root), "the checks create nothing");
        File.WriteAllText(f.In("scskiller.log"), "legacy");
        RecorderManager.MigrateLegacyFiles(f.ExeDir);
        Assert.IsTrue(File.Exists(f.In("shaderless.log")));
    }

    sealed class NoDriver : IDriverBackend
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
}
