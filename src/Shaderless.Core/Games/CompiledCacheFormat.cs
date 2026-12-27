using Shaderless.Core.Drivers;

namespace Shaderless.Core.Games;

/// <summary>One driver folder (Mesa) or leaf folder (NVIDIA) with something compiled, against the game's.</summary>
/// <param name="OnlyGame">Entries only the game's folder has.</param>
/// <param name="Lost">Of those, what Replace would remove.</param>
/// <param name="Data">Whatever the format needs again when it writes.</param>
internal sealed record FolderDiff(ICacheFormat Format, string Relative, string SourceDir, string TargetDir,
    long New, long Common, long OnlyGame, long Lost, object? Data = null);

/// <summary>One step of the write, in order: a staged file moves to <paramref name="Target"/>, or (no staged file) Target is deleted.</summary>
internal sealed record StagedOp(string Target, string? Tmp);

/// <summary>What differs between a Mesa and an NVIDIA compiled cache (docs/offline-eac-session.md, 6.8 item 3): where the
/// folders are, how entries are compared and how a folder is rewritten. Backup, undo, recovery, locks and the screens are common.</summary>
internal interface ICacheFormat
{
    /// <summary>Folders of this format with something compiled under <paramref name="source"/>, with the counts against the game's.</summary>
    List<FolderDiff> Diff(string source, string gameCache, CacheApplyOptions options);

    /// <summary>Entries in the game's folders that have no compiled counterpart (counted by a comparison, never lost by Replace).</summary>
    long OnlyGameElsewhere(string source, string gameCache);

    /// <summary>Files whose size and time say whether a comparison is still valid.</summary>
    IEnumerable<string> WatchedFiles(string source, string gameCache);

    /// <summary>Why the folder can't be written, or null. Nothing was written yet.</summary>
    string? Check(FolderDiff d, string kind, CacheApplyOptions options);

    /// <summary>The files the change touches, new ones included, in write order.</summary>
    IReadOnlyList<string> Files(FolderDiff d, string kind, CacheApplyOptions options);

    /// <summary>Files that aren't touched but mustn't be open while the change is made.</summary>
    IReadOnlyList<string> Guarded(FolderDiff d);

    long IncomingBytes(FolderDiff d, string kind);

    /// <summary>True when the change creates files the game only reads through the Proton hook.</summary>
    bool NeedsHook(FolderDiff d, string kind);

    /// <summary>Writes the new files next to their targets and checks them. Throws <see cref="IOException"/> when they aren't right.</summary>
    List<StagedOp> Stage(FolderDiff d, string kind, Func<string, string> temp, CacheApplyOptions options);

    /// <summary>Whether what is in <paramref name="dir"/> still reads as a whole.</summary>
    bool Coherent(string dir);

    /// <summary>Writes order: data before index (for NVIDIA, .bin before .toc).</summary>
    bool IsIndex(string path);
}

internal static class CacheFormats
{
    public static readonly ICacheFormat[] All = [new FossilizeFormat(), new NvdcFormat()];

    public static bool IsIndexFile(string path) => All.Any(f => f.IsIndex(path));
}

/// <summary>Mesa: <c>mesa_shader_cache_sf/&lt;key&gt;/&lt;gpu&gt;/foz_cache.foz</c> and <c>foz_cache_idx.foz</c>.</summary>
internal sealed class FossilizeFormat : ICacheFormat
{
    const string FozFolder = "mesa_shader_cache_sf";
    sealed record Compiled(List<FozRecord> Source, List<FozRecord> New);

    public static List<string> DriverFolders(string root)
    {
        string sf = Path.Combine(root, FozFolder);
        var list = new List<string>();
        if (!Directory.Exists(sf)) return list;
        foreach (var key in Directory.GetDirectories(sf))
            foreach (var gpu in Directory.GetDirectories(key))
                if (FozDb.Exists(gpu))
                    list.Add(Path.GetRelativePath(sf, gpu));
        list.Sort(StringComparer.Ordinal);
        return list;
    }

    public List<FolderDiff> Diff(string source, string gameCache, CacheApplyOptions options)
    {
        var result = new List<FolderDiff>();
        foreach (var relative in DriverFolders(source))
        {
            string from = Path.Combine(source, FozFolder, relative), to = Path.Combine(gameCache, FozFolder, relative);
            if (!File.Exists(Path.Combine(from, FozDb.DataName)) || !File.Exists(Path.Combine(from, FozDb.IndexName))) continue;
            var compiled = FozDb.Read(from, tolerateTornTail: true);
            if (compiled.Count == 0) continue;   // an empty database never replaces anything
            var game = FozDb.Exists(to) ? FozDb.Read(to) : [];
            var have = game.Select(r => r.Key).ToHashSet();
            var seen = new HashSet<FozKey>();
            var add = new List<FozRecord>();
            long common = 0;
            foreach (var r in compiled)
            {
                if (!seen.Add(r.Key)) continue;
                if (have.Contains(r.Key)) common++;
                else add.Add(r);
            }
            result.Add(new(this, relative, from, to, add.Count, common, have.Count - common, have.Count - common, new Compiled(compiled, add)));
        }
        return result;
    }

    public long OnlyGameElsewhere(string source, string gameCache) => 0;   // a driver folder the game has alone isn't counted

    public IEnumerable<string> WatchedFiles(string source, string gameCache) =>
        DriverFolders(source).SelectMany(f => new[] { source, gameCache }
            .SelectMany(root => new[] { FozDb.DataName, FozDb.IndexName }.Select(n => Path.Combine(root, FozFolder, f, n))));

    public string? Check(FolderDiff d, string kind, CacheApplyOptions options) =>
        File.Exists(Path.Combine(d.TargetDir, FozDb.DataName)) != File.Exists(Path.Combine(d.TargetDir, FozDb.IndexName))
            ? $"{d.TargetDir} has only one of the two cache files" : null;

    public IReadOnlyList<string> Files(FolderDiff d, string kind, CacheApplyOptions options) =>
        [Path.Combine(d.TargetDir, FozDb.DataName), Path.Combine(d.TargetDir, FozDb.IndexName)];

    public IReadOnlyList<string> Guarded(FolderDiff d) => [];

    public long IncomingBytes(FolderDiff d, string kind) => kind == "add"
        ? ((Compiled)d.Data!).New.Sum(r => r.PayloadSize + 120L)
        : Files(d, kind, new CacheApplyOptions()).Select(f => new FileInfo(Path.Combine(d.SourceDir, Path.GetFileName(f))).Length).Sum();

    public bool NeedsHook(FolderDiff d, string kind) => false;

    public List<StagedOp> Stage(FolderDiff d, string kind, Func<string, string> temp, CacheApplyOptions options)
    {
        var c = (Compiled)d.Data!;
        string data = Path.Combine(d.TargetDir, FozDb.DataName), index = Path.Combine(d.TargetDir, FozDb.IndexName);
        string dataTmp = temp(data), indexTmp = temp(index);
        long expected;
        if (kind == "add")
        {
            expected = (FozDb.Exists(d.TargetDir) ? FozDb.Read(d.TargetDir).Count : 0) + c.New.Count;
            FozDb.WriteAppended(d.TargetDir, d.SourceDir, c.New, dataTmp, indexTmp);
        }
        else
        {
            // the entries read by the comparison: a partial tail of the source is left out
            expected = c.Source.Count;
            CompiledCache.CopyDurably(Path.Combine(d.SourceDir, FozDb.DataName), dataTmp);
            CompiledCache.CopyDurably(Path.Combine(d.SourceDir, FozDb.IndexName), indexTmp);
            FozDb.Read(dataTmp, indexTmp, tolerateTornTail: true, verifyPayloads: true, out long valid);
            using var trim = new FileStream(indexTmp, FileMode.Open, FileAccess.Write);
            trim.SetLength(valid);
        }
        if (FozDb.Read(dataTmp, indexTmp, false, false, out _).Count != expected)
            throw new IOException($"the new cache for {d.TargetDir} doesn't hold what it should");
        return [new(data, dataTmp), new(index, indexTmp)];
    }

    public bool Coherent(string dir)
    {
        try { if (FozDb.Exists(dir)) FozDb.Read(dir); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public bool IsIndex(string path) => Path.GetFileName(path) == FozDb.IndexName;
}
