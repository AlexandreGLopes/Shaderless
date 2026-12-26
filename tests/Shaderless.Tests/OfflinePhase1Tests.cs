using System.Reflection;
using Shaderless.Engine.App;
using Shaderless.Engine.FromSoft;

namespace Shaderless.Tests;

/// <summary>Phase 1 of docs/offline-eac-session.md: FromSoftware file names on a case-sensitive file system, and Oodle on
/// Linux. No network: downloads are fakes.</summary>
[TestClass]
public class OfflinePhase1Tests
{
    string _root = null!;

    [TestInitialize]
    public void Init() => _root = Directory.CreateTempSubdirectory("shaderless-p1f-").FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, true);

    void Touch(params string[] names)
    {
        foreach (var n in names)
        {
            var path = Path.Combine(_root, n);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "x");
        }
    }

    List<string> SourceFiles(string exe)
    {
        var title = FromSoftReader.Titles.Single(t => t.Exe == exe);
        var method = typeof(FromSoftReader).GetMethod("SourceFiles", BindingFlags.NonPublic | BindingFlags.Static)!;
        return ((IEnumerable<FileInfo>)method.Invoke(null, [_root, title])!).Select(f => f.Name).ToList();
    }

    [TestMethod]
    [DataRow("data0.bhd data0.bdt data1.bhd data1.bdt", "data0.bhd data1.bhd")]
    [DataRow("DATA0.BHD DATA0.BDT DATA1.BHD DATA1.BDT", "DATA0.BHD DATA1.BHD")]
    [DataRow("DaTa1.bHd dAtA1.BdT data0.BHD Data0.bdt", "data0.BHD DaTa1.bHd")]
    [DataRow("data0.bhd data1.bdt data2.bhd data2.bdt", "data2.bhd")]
    public void FromSoft_Finds_Archives_Ignoring_Case_In_Title_Order(string files, string expected)
    {
        Touch(files.Split(' '));
        CollectionAssert.AreEqual(expected.Split(' '), SourceFiles("nightreign.exe"));
    }

    [TestMethod]
    public void FromSoft_Prefers_The_Exact_Name()
    {
        if (!OperatingSystem.IsLinux()) Assert.Inconclusive("needs a case-sensitive file system");
        Touch("data0.bhd", "Data0.bhd", "DATA0.bhd", "Data0.bdt");
        CollectionAssert.AreEqual(new[] { "Data0.bhd" }, SourceFiles("nightreign.exe"));
    }

    [TestMethod]
    [DataRow("shader")]
    [DataRow("SHADER")]
    [DataRow("Shader")]
    public void FromSoft_Finds_Loose_Shader_Folder_Ignoring_Case(string folder)
    {
        Touch($"{folder}/b.shaderbnd.DCX", $"{folder}/a.shaderbnd.dcx", $"{folder}/c.txt");
        CollectionAssert.AreEqual(new[] { "a.shaderbnd.dcx", "b.shaderbnd.DCX" }, SourceFiles("DarkSoulsRemastered.exe"));
    }

    [TestMethod]
    [DataRow("unknown.bhd", "unknown.bdt")]
    [DataRow("Unknown.BHD", "unknown.Bdt")]
    public void FromSoft_Detects_Unknown_Title_Ignoring_Case(string bhd, string bdt)
    {
        File.WriteAllBytes(Path.Combine(_root, bhd), new byte[256]);
        Touch(bdt, "other.exe");
        var game = new Shaderless.Engine.Game("1", "x", Shaderless.Engine.Store.Manual, _root, Path.Combine(_root, "other.exe"));
        Assert.AreEqual(FromSoftReader.Family, new FromSoftReader(_root, _ => null).Detect(game)?.Family);
    }

    [TestMethod]
    [DataRow("liboodle-data-shared.so")]
    [DataRow("oodle-data-shared.dll")]
    public void Codecs_Refuses_Wrong_Hash(string name)
    {
        var ex = Assert.ThrowsExactly<InvalidDataException>(() =>
            Codecs.Ensure(name, p => { File.WriteAllText(p, "not oodle"); return true; }, _root, seedDir: Path.Combine(_root, "none")));
        StringAssert.Contains(ex.Message, "Oodle");
        Assert.IsFalse(File.Exists(Path.Combine(_root, name)));
    }

    [TestMethod]
    public void Codecs_Never_Keeps_An_Unpinned_File()
    {
        Assert.ThrowsExactly<InvalidDataException>(() =>
            Codecs.Ensure("other.so", p => { File.WriteAllText(p, "x"); return true; }, _root, seedDir: Path.Combine(_root, "none")));
        Assert.IsFalse(File.Exists(Path.Combine(_root, "other.so")));
    }

    [TestMethod]
    public void Codecs_Download_Failure_Names_Oodle()
    {
        Func<string, bool>[] failures =
        [
            _ => false,
            p => { File.WriteAllText(p, "partial"); throw new HttpRequestException("offline"); },
            _ => throw new TaskCanceledException("timed out", new TimeoutException()),
        ];
        foreach (var download in failures)
        {
            var ex = Assert.ThrowsExactly<InvalidDataException>(() =>
                Codecs.Ensure("liboodle-data-shared.so", download, _root, seedDir: Path.Combine(_root, "none")));
            StringAssert.Contains(ex.Message, "Oodle");
            Assert.IsFalse(File.Exists(Path.Combine(_root, "liboodle-data-shared.so")));
        }
    }
}
