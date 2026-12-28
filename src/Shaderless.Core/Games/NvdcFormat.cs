using System.Buffers.Binary;
using Shaderless.Core.Drivers;

namespace Shaderless.Core.Games;

/// <summary>NVIDIA proprietary driver (docs/offline-eac-session.md, 6.8): <c>nvidiav1/GLCache/&lt;key A&gt;/&lt;key B&gt;/</c> holds
/// <c>.bin</c>/<c>.toc</c> pairs. A <c>.toc</c> is a 32-byte header (<c>CDVN</c> or <c>NVDC</c>) and 24-byte entries: a 16-byte
/// key (k0, k1), the offset and the payload size of a record in the <c>.bin</c>. A record is 32 bytes and the payload; the
/// <c>.bin</c> starts with the same 32-byte header. Payloads are zstd with a dictionary that belongs to the file
/// (the <c>_NVDICT_</c> record), and are never read or converted here.</summary>
internal sealed class NvdcFormat : ICacheFormat
{
    const string GlRelative = "nvidiav1/GLCache", SteamName = "steam_shader_cache";
    static readonly ulong DictTag = BinaryPrimitives.ReadUInt64LittleEndian("_NVDICT_"u8);

    public sealed record Entry(ulong K0, ulong K1, uint Offset, uint Size);

    /// <summary>A pair of files with its entries, without the dictionary one.</summary>
    public sealed class Pair(string name, string bin, string toc, byte[] header, List<Entry> entries, long binLength)
    {
        public string Name { get; } = name;
        public string Bin { get; } = bin;
        public string Toc { get; } = toc;
        public byte[] Header { get; } = header;
        public List<Entry> Entries { get; } = entries;
        public long BinLength { get; } = binLength;
        public bool IsSteam => Name == SteamName;
    }

    sealed record Part(int Number, uint DictId, byte[] Header, byte[] DictRecord, byte[] DictToc, List<(Pair Source, Entry Entry)> Records, long Bytes);

    sealed record Plan(List<Pair> Compiled, List<Pair> Game, List<(Pair Source, Entry Entry)> New, long Lost, uint GameDictId);

    static string Gl(string root) => Path.Combine(root, "nvidiav1", "GLCache");

    // ---- reading ----

    /// <param name="check">Check that every record lies inside the .bin (the pair is going to be copied).</param>
    static Pair ReadPair(string toc, bool check)
    {
        string bin = Path.ChangeExtension(toc, ".bin");
        byte[] bytes = File.ReadAllBytes(toc);
        if (!ProtonRunner.IsNvdcHeader(bytes)) throw new IOException($"{toc} isn't an NVIDIA shader cache index");
        long binLength = File.Exists(bin) ? new FileInfo(bin).Length : -1;
        if (check && binLength < 32) throw new IOException($"{bin} is missing or too short");
        var entries = new List<Entry>((bytes.Length - 32) / 24);
        for (int pos = 32; pos + 24 <= bytes.Length; pos += 24)
        {
            ulong k0 = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(pos)), k1 = BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(pos + 8));
            if (k1 == DictTag) continue;
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 16)), size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(pos + 20));
            if (check && (offset < 32 || offset + 32L + size > binLength)) throw new IOException($"{toc} has an entry outside {bin}");
            entries.Add(new(k0, k1, offset, size));
        }
        return new(Path.GetFileNameWithoutExtension(toc), bin, toc, bytes[..32], entries, binLength);
    }

    /// <summary>The merged file first, then the parts in order: what comes first keeps an entry that is in more than one.</summary>
    static List<Pair> ReadPairs(string leaf, bool check) => !Directory.Exists(leaf) ? [] :
        [.. Directory.GetFiles(leaf, "*.toc")
            .OrderBy(t => Path.GetFileNameWithoutExtension(t) == "steamapp_merged_shader_cache" ? 0 : 1)
            .ThenBy(t => ProtonRunner.TryParseShaderlessGamePart(t, out _, out int i) ? i : int.MaxValue)
            .ThenBy(t => t, StringComparer.Ordinal).Select(t => ReadPair(t, check))];

    /// <summary>Leaf folders (relative to GLCache) that hold at least one index.</summary>
    static List<string> Leaves(string glRoot) => !Directory.Exists(glRoot) ? [] :
        [.. Directory.GetFiles(glRoot, "*.toc", SearchOption.AllDirectories)
            .Select(t => Path.GetRelativePath(glRoot, Path.GetDirectoryName(t)!)).Where(r => r != ".").Distinct().Order(StringComparer.Ordinal)];

    static HashSet<(ulong, ulong)> Keys(IEnumerable<Pair> pairs) => pairs.SelectMany(p => p.Entries).Select(e => (e.K0, e.K1)).ToHashSet();

    /// <summary>The header the game reads its files with: its own files, not Steam's, when it has any.</summary>
    static byte[]? GameHeader(List<Pair> game) => (game.FirstOrDefault(p => !p.IsSteam) ?? game.FirstOrDefault())?.Header;

    // ---- comparison ----

    public List<FolderDiff> Diff(string source, string gameCache, CacheApplyOptions options)
    {
        var result = new List<FolderDiff>();
        var activeDictIds = ProtonRunner.BuildNvidiaReadOnlyList(Gl(gameCache)).ActiveDictIds;
        foreach (var leaf in Leaves(Gl(source)))
        {
            string from = Path.Combine(Gl(source), leaf), to = Path.Combine(Gl(gameCache), leaf);
            var compiled = ReadPairs(from, check: true);
            var seen = new HashSet<(ulong, ulong)>();
            var unique = new List<(Pair, Entry)>();
            foreach (var p in compiled)
                foreach (var e in p.Entries)
                    if (seen.Add((e.K0, e.K1))) unique.Add((p, e));
            if (unique.Count == 0) continue;   // an empty cache never replaces anything
            var game = ReadPairs(to, check: false);
            var have = Keys(game);
            var add = unique.Where(u => !have.Contains((u.Item2.K0, u.Item2.K1))).ToList();
            long common = unique.Count - add.Count, only = have.Count - common;
            var keep = Keys(game.Where(p => p.IsSteam));   // Replace leaves Steam's file alone
            long lost = have.Count(k => !seen.Contains(k) && !keep.Contains(k));
            result.Add(new(this, leaf, from, to, add.Count, common, only, lost, new Plan(compiled, game, add, lost, activeDictIds.GetValueOrDefault(Path.GetFullPath(to)))));
        }
        return result;
    }

    public long OnlyGameElsewhere(string source, string gameCache)
    {
        var compiled = Leaves(Gl(source)).ToHashSet();
        return Leaves(Gl(gameCache)).Where(l => !compiled.Contains(l))
            .Sum(l => (long)Keys(ReadPairs(Path.Combine(Gl(gameCache), l), check: false)).Count);
    }

    public IEnumerable<string> WatchedFiles(string source, string gameCache) =>
        new[] { Gl(source), Gl(gameCache) }.Where(Directory.Exists).SelectMany(root =>
            Directory.GetFiles(root, "*", SearchOption.AllDirectories).Where(f => f.EndsWith(".toc", StringComparison.Ordinal) || f.EndsWith(".bin", StringComparison.Ordinal)));

    // ---- what a change does ----

    static Plan PlanOf(FolderDiff d) => (Plan)d.Data!;

    static bool Replaced(Pair p) => !p.IsSteam;

    public string? Check(FolderDiff d, string kind, CacheApplyOptions options)
    {
        var plan = PlanOf(d);
        var compiledHeader = plan.Compiled[0].Header;
        if (plan.Compiled.Any(p => !p.Header.AsSpan().SequenceEqual(compiledHeader)))
            return $"The compiled files in {d.SourceDir} don't share one header";
        if (kind == "add")
        {
            if (GameHeader(plan.Game) is { } game && !game.AsSpan().SequenceEqual(compiledHeader))
                return $"The compiled cache has a different header than the game's in {d.TargetDir} (another driver, GPU or executable). Use Replace instead";
            foreach (var source in plan.New.Select(n => n.Source).Distinct())
            {
                if (!ProtonRunner.TryExtractNvidiaDictRecord(source.Bin, source.Toc, out uint dictId, out _, out _, out _))
                    return $"{source.Bin} has no dictionary record, so its entries can't be read from a new file";
                if (plan.GameDictId != 0 && dictId != plan.GameDictId)
                    return $"The compiled cache uses another dictionary than the game's in {d.TargetDir}, and the driver wouldn't read it " +
                        "together with the game's. Compile again, now that the game has a cache, and then Add";
            }
        }
        else
        {
            foreach (var bin in Directory.Exists(d.TargetDir) ? Directory.GetFiles(d.TargetDir, "*.bin") : [])
                if (!File.Exists(Path.ChangeExtension(bin, ".toc")) && Path.GetFileNameWithoutExtension(bin) != SteamName)
                    return $"{bin} has no index file";
            foreach (var toc in Directory.Exists(d.TargetDir) ? Directory.GetFiles(d.TargetDir, "*.toc") : [])
                if (!File.Exists(Path.ChangeExtension(toc, ".bin")) && Path.GetFileNameWithoutExtension(toc) != SteamName)
                    return $"{toc} has no data file";
        }
        return null;
    }

    /// <summary>One new part (or more, when a part would pass the limit) for each dictionary the new entries need.</summary>
    static List<Part> PlanParts(FolderDiff d, long maxBytes)
    {
        var plan = PlanOf(d);
        int next = 1 + (Directory.Exists(d.TargetDir)
            ? Directory.GetFiles(d.TargetDir, "*.bin").Select(f => ProtonRunner.TryParseShaderlessGamePart(f, out _, out int i) ? i : 0).DefaultIfEmpty(0).Max() : 0);
        var header = GameHeader(plan.Game) ?? plan.Compiled[0].Header;
        var parts = new List<Part>();
        // records are copied as they are, so each part holds the ones of a single dictionary (a file's dictionary is its own)
        var dictOf = plan.New.Select(n => n.Source).Distinct().ToDictionary(p => p, p =>
            ProtonRunner.TryExtractNvidiaDictRecord(p.Bin, p.Toc, out uint id, out _, out var toc24, out var rec)
                ? (Id: id, Toc: toc24, Record: rec)
                : throw new IOException($"{p.Bin} has no dictionary record"));
        foreach (var group in plan.New.GroupBy(n => dictOf[n.Source].Id).OrderBy(g => g.Key))
        {
            var (dictId, dictToc, dictRecord) = dictOf[group.First().Source];
            Part Open() => new(next++, dictId, header, dictRecord, dictToc, [], 32 + dictRecord.Length);
            var part = Open();
            foreach (var (src, entry) in group)
            {
                long size = 32L + entry.Size;
                if (part.Records.Count > 0 && part.Bytes + size > maxBytes) { parts.Add(part); part = Open(); }
                part.Records.Add((src, entry));
                part = part with { Bytes = part.Bytes + size };
            }
            parts.Add(part);
        }
        // the number of a part is free: nothing exists under it
        while (parts.Any(p => File.Exists(Path.Combine(d.TargetDir, $"shaderless_part{p.Number}.bin")) || File.Exists(Path.Combine(d.TargetDir, $"shaderless_part{p.Number}.toc"))))
            parts = [.. parts.Select(p => p with { Number = p.Number + 1 })];
        return parts;
    }

    static string PartPath(FolderDiff d, int number, string extension) => Path.Combine(d.TargetDir, $"shaderless_part{number}{extension}");

    public IReadOnlyList<string> Files(FolderDiff d, string kind, CacheApplyOptions options)
    {
        var plan = PlanOf(d);
        if (kind == "add")
            return [.. PlanParts(d, options.MaxPartBytes).SelectMany(p => new[] { PartPath(d, p.Number, ".bin"), PartPath(d, p.Number, ".toc") })];
        var names = plan.Compiled.Where(Replaced).Select(p => p.Name).ToHashSet();
        var files = new List<string>();
        foreach (var n in names.Concat(plan.Game.Where(Replaced).Select(p => p.Name).Where(n => !names.Contains(n))))
        {
            files.Add(Path.Combine(d.TargetDir, n + ".bin"));
            files.Add(Path.Combine(d.TargetDir, n + ".toc"));
        }
        return files;
    }

    public IReadOnlyList<string> Guarded(FolderDiff d) => !Directory.Exists(d.TargetDir) ? [] :
        [.. Directory.GetFiles(d.TargetDir, "steamapp_shader_cache*")];

    public long IncomingBytes(FolderDiff d, string kind)
    {
        var plan = PlanOf(d);
        return kind == "add"
            ? plan.New.Sum(n => 32L + n.Entry.Size) + 32L * (plan.New.Count + 2) + plan.New.Select(n => n.Source).Distinct().Count() * (1L << 20)
            : plan.Compiled.Where(Replaced).Sum(p => p.BinLength + new FileInfo(p.Toc).Length);
    }

    public bool NeedsHook(FolderDiff d, string kind) =>
        kind == "add" || PlanOf(d).Compiled.Where(Replaced).Any(p => p.Name != "steamapp_merged_shader_cache");

    // ---- writing ----

    public List<StagedOp> Stage(FolderDiff d, string kind, Func<string, string> temp, CacheApplyOptions options)
    {
        var plan = PlanOf(d);
        var binOps = new List<StagedOp>();
        var tocOps = new List<StagedOp>();
        if (kind == "add")
        {
            foreach (var part in PlanParts(d, options.MaxPartBytes))
            {
                string bin = PartPath(d, part.Number, ".bin"), toc = PartPath(d, part.Number, ".toc"), binTmp = temp(bin), tocTmp = temp(toc);
                WritePart(part, binTmp, tocTmp);
                var written = ReadPair(tocTmp, check: false);
                if (CountRecords(tocTmp) != part.Records.Count + 1 || new FileInfo(binTmp).Length != part.Bytes + 0)
                    throw new IOException($"the new part for {d.TargetDir} doesn't hold what it should");
                Verify(written, binTmp);
                binOps.Add(new(bin, binTmp));
                tocOps.Add(new(toc, tocTmp));
            }
        }
        else
        {
            var replaced = plan.Compiled.Where(Replaced).ToList();
            foreach (var p in replaced)
            {
                string bin = Path.Combine(d.TargetDir, p.Name + ".bin"), toc = Path.Combine(d.TargetDir, p.Name + ".toc"), binTmp = temp(bin), tocTmp = temp(toc);
                CompiledCache.CopyDurably(p.Bin, binTmp);
                CompiledCache.CopyDurably(p.Toc, tocTmp);
                var copy = ReadPair(tocTmp, check: false);
                if (copy.Entries.Count != p.Entries.Count || new FileInfo(binTmp).Length != p.BinLength) throw new IOException($"the copy of {p.Bin} doesn't match it");
                Verify(copy, binTmp);
                binOps.Add(new(bin, binTmp));
                tocOps.Add(new(toc, tocTmp));
            }
            var kept = replaced.Select(p => p.Name).ToHashSet();
            // what the game has under other names goes: the index first, so nothing points to missing data
            foreach (var p in plan.Game.Where(g => Replaced(g) && !kept.Contains(g.Name)))
            {
                tocOps.Add(new(p.Toc, null));
                if (File.Exists(p.Bin)) tocOps.Add(new(p.Bin, null));
            }
        }
        return [.. binOps, .. tocOps];   // data before index
    }

    static long CountRecords(string toc) => (new FileInfo(toc).Length - 32) / 24;

    /// <summary>Every record starts where the index says and says its own size; the file doesn't end in the middle of one.</summary>
    static void Verify(Pair pair, string binPath)
    {
        using var bin = new FileStream(binPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var head = new byte[32];
        foreach (var e in pair.Entries)
        {
            if (e.Offset < 32 || e.Offset + 32L + e.Size > bin.Length) throw new IOException($"{binPath} has an entry outside the file");
            bin.Position = e.Offset;
            bin.ReadExactly(head);
            if (head[0] != 0x9d || head[1] != 0xa1 || head[2] != 0x46 || head[3] != 0x98 || BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(28)) != e.Size)
                throw new IOException($"{binPath} has a record that isn't what the index says");
        }
    }

    static void WritePart(Part part, string binPath, string tocPath)
    {
        using var bin = new FileStream(binPath, FileMode.Create, FileAccess.Write);
        using var toc = new FileStream(tocPath, FileMode.Create, FileAccess.Write);
        bin.Write(part.Header);
        toc.Write(part.Header);
        bin.Write(part.DictRecord);
        toc.Write(part.DictToc);   // the dictionary entry points to the first record, at 32
        var sources = new Dictionary<string, FileStream>();
        try
        {
            var entry = new byte[24];
            var tocBytes = new Dictionary<string, byte[]>();
            long position = 32 + part.DictRecord.Length;
            foreach (var (source, e) in part.Records)
            {
                if (!sources.TryGetValue(source.Bin, out var from))
                    sources[source.Bin] = from = new FileStream(source.Bin, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var record = new byte[32 + e.Size];
                from.Position = e.Offset;
                from.ReadExactly(record);
                if (record[0] != 0x9d || record[1] != 0xa1 || record[2] != 0x46 || record[3] != 0x98 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(28)) != e.Size)
                    throw new IOException($"{source.Bin} has a record that isn't what its index says");
                bin.Write(record);
                BinaryPrimitives.WriteUInt64LittleEndian(entry, e.K0);
                BinaryPrimitives.WriteUInt64LittleEndian(entry.AsSpan(8), e.K1);
                BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(16), (uint)position);
                BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(20), e.Size);
                toc.Write(entry);
                position += record.Length;
            }
        }
        finally { foreach (var f in sources.Values) f.Dispose(); }
        bin.Flush(flushToDisk: true);
        toc.Flush(flushToDisk: true);
    }

    public bool Coherent(string dir)
    {
        try
        {
            foreach (var toc in Directory.GetFiles(dir, "*.toc"))
            {
                if (!File.Exists(Path.ChangeExtension(toc, ".bin"))) continue;
                var pair = ReadPair(toc, check: true);
                if (pair.Entries.Count > 0) Verify(pair, pair.Bin);
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public bool IsIndex(string path) => path.EndsWith(".toc", StringComparison.Ordinal);
}
