namespace Shaderless.Core.Games;

/// <summary>Section 5.10, item 5: what is backed up before a game that isn't in the catalog opens. Its saves aren't known,
/// so AppData, Documents and Saved Games of the prefix's user are copied, minus caches, within a size limit.</summary>
public static class OfflineSaves
{
    public const long Limit = 2L * 1024 * 1024 * 1024;
    public const int BackupsKept = 2;

    public static readonly IReadOnlyList<string> Roots = ["AppData", "Documents", "Saved Games"];
    static readonly string[] ExcludedFolders =
    [
        "AppData/Local/Temp", "AppData/Local/Microsoft", "AppData/LocalLow/Microsoft",
        "AppData/Local/D3DSCache", "AppData/Local/NVIDIA", "AppData/Local/AMD",
    ];
    static readonly string[] ExcludedNames = ["Cache", "GPUCache", "ShaderCache", "CEF"];

    /// <param name="Folders">the roots that exist</param>
    /// <param name="Largest">the three biggest folders, down to three levels, as "relative path (bytes)"</param>
    public sealed record Plan(IReadOnlyList<string> Folders, long Bytes, IReadOnlyList<(string Path, long Bytes)> Largest);

    /// <summary>&lt;prefix&gt;/drive_c/users/steamuser. The scan's prefix is .../compatdata/&lt;appid&gt;/pfx; the fallback is the
    /// same library's.</summary>
    public static string UserDir(string appId, string installPath, string? prefixPath)
    {
        string prefix = prefixPath ?? Path.Combine(Directory.GetParent(installPath)!.Parent!.FullName, "compatdata", appId, "pfx");
        if (!Directory.Exists(Path.Combine(prefix, "drive_c")) && Directory.Exists(Path.Combine(prefix, "pfx", "drive_c")))
            prefix = Path.Combine(prefix, "pfx");
        return Path.Combine(prefix, "drive_c", "users", "steamuser");
    }

    /// <summary>Size of what would be copied, without copying. Links are never followed.</summary>
    public static Plan Measure(string userDir)
    {
        var folders = new List<string>();
        var perFolder = new Dictionary<string, long>(StringComparer.Ordinal);
        long total = 0;
        foreach (var root in Roots)
        {
            if (!IsRealFolder(Path.Combine(userDir, root))) continue;
            folders.Add(root);
            Walk(userDir, root, _ => { }, file =>
            {
                long size = file.Length;
                total += size;
                // AppData/Local/<game> and Documents/<game>: one level per file, so the biggest folders don't nest
                var parts = file.FullName[(userDir.Length + 1)..].Split('/');
                int depth = Math.Min(parts.Length - 1, root == "AppData" ? 3 : 2);
                string key = string.Join('/', parts.Take(depth));
                perFolder[key] = perFolder.GetValueOrDefault(key) + size;
            });
        }
        var largest = perFolder.OrderByDescending(f => f.Value).ThenBy(f => f.Key, StringComparer.Ordinal)
            .Take(3).Select(f => (f.Key, f.Value)).ToList();
        return new(folders, total, largest);
    }

    /// <summary>Copies what <see cref="Measure"/> counted into <paramref name="target"/>, as AppData/..., Documents/...</summary>
    public static void Copy(string userDir, Plan plan, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var root in plan.Folders)
            Walk(userDir, root,
                dir => Directory.CreateDirectory(Path.Combine(target, dir.FullName[(userDir.Length + 1)..])),
                file =>
                {
                    using var from = file.OpenRead();
                    using var to = new FileStream(Path.Combine(target, file.FullName[(userDir.Length + 1)..]), FileMode.CreateNew, FileAccess.Write);
                    from.CopyTo(to);
                    to.Flush(flushToDisk: true);
                });
    }

    public static string Describe(Plan plan) =>
        $"{FormatBytes(plan.Bytes)}" + (plan.Largest.Count == 0 ? "" :
            $" (largest: {string.Join(", ", plan.Largest.Select(l => $"{l.Path} {FormatBytes(l.Bytes)}"))})");

    public static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GiB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MiB",
        _ => $"{bytes / 1024.0:0.0} KiB",
    };

    static bool IsRealFolder(string path)
    {
        var info = new DirectoryInfo(path);
        return info.Exists && info.LinkTarget == null;
    }

    /// <summary>Every folder and file under <paramref name="relative"/> that isn't excluded and isn't a link, parents first.</summary>
    static void Walk(string userDir, string relative, Action<DirectoryInfo> onDirectory, Action<FileInfo> onFile)
    {
        var top = new DirectoryInfo(Path.Combine(userDir, relative));
        onDirectory(top);
        foreach (var entry in top.EnumerateFileSystemInfos())
        {
            string child = relative + "/" + entry.Name;
            if (entry.LinkTarget != null) continue;
            if (entry is DirectoryInfo)
            {
                if (ExcludedNames.Contains(entry.Name, StringComparer.OrdinalIgnoreCase) ||
                    ExcludedFolders.Contains(child, StringComparer.OrdinalIgnoreCase)) continue;
                Walk(userDir, child, onDirectory, onFile);
            }
            else onFile((FileInfo)entry);
        }
    }
}
