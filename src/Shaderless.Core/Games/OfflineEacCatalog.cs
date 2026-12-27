using System.Text.Json;
using System.Text.Json.Serialization;
using Shaderless.Core.Models;

namespace Shaderless.Core.Games;

/// <summary>One game an offline session can be opened for (docs/offline-eac-session.md, 5.2 and 5.10). Paths use '/':
/// <paramref name="Launcher"/> and <paramref name="Exe"/> from the install folder, <paramref name="Saves"/> from the
/// prefix's drive_c/users/steamuser. A game that isn't <paramref name="Tested"/> has no <paramref name="Launcher"/> (it comes from
/// Steam's command) and no <paramref name="Saves"/>: <see cref="SaveFolders"/> says what was backed up instead.</summary>
public sealed record OfflineEacGame(string AppId, string? Launcher, string Exe, string? Saves, bool Tested = true)
{
    /// <summary>Folders backed up, relative to drive_c/users/steamuser. Set for a game that isn't tested, once it is known.</summary>
    public IReadOnlyList<string>? SaveFolders { get; init; }

    [JsonIgnore] public string ExeName => Exe[(Exe.LastIndexOf('/') + 1)..];
    [JsonIgnore] public string ExeRelativeDir => Exe.Contains('/') ? Exe[..Exe.LastIndexOf('/')] : "";
}

/// <summary>Fixed list in code: the games tested on Linux. Upstream's offline-eac.json is deliberately not used.</summary>
public static class OfflineEacCatalog
{
    public static IReadOnlyList<OfflineEacGame> All { get; } =
    [
        new("1245620", "Game/start_protected_game.exe", "Game/eldenring.exe", "AppData/Roaming/EldenRing"),
        new("1501750", "LOTF2.exe", "LOTF2/Binaries/Win64/LOTF2-Win64-Shipping.exe", "AppData/Local/LOTF2/Saved/SaveGames"),
        new("2622380", "Game/start_protected_game.exe", "Game/nightreign.exe", "AppData/Roaming/Nightreign"),
    ];

    public static OfflineEacGame? Find(string? appId) => All.FirstOrDefault(g => g.AppId == appId);
}

/// <summary>Section 5.10: which entry a game gets. The catalog's when it is there; otherwise, with the option on, the one
/// EasyAntiCheat's own settings.json points to.</summary>
public static class OfflineEacResolver
{
    /// <summary>Null: no offline session for this game.</summary>
    public static OfflineEacGame? Resolve(GameInfo game, AppSettings? settings = null)
    {
        if (game.Source != GameSource.Steam || game.IsFlatpak || game.Id != game.RawId || !OfflineSessionStore.IsValidAppId(game.Id))
            return null;
        if (OfflineEacCatalog.Find(game.Id) is { } tested) return tested;
        if (!(settings ?? SettingsManager.Load()).OfflineRecordUntested) return null;
        return FromEasyAntiCheat(game.Id, game.InstallPath);
    }

    /// <summary>"tested", "untested" or null, for the UI.</summary>
    public static string? Kind(GameInfo game, AppSettings? settings = null) =>
        Resolve(game, settings) is { } entry ? (entry.Tested ? "tested" : "untested") : null;

    /// <summary>True when an offline session could be started for the game or one is still pending (the compile lock applies).</summary>
    public static bool IsCapableOrPending(GameInfo game) =>
        game.Source == GameSource.Steam && (Resolve(game) != null || OfflineSessionStore.HasJournal(game.RawId));

    static OfflineEacGame? FromEasyAntiCheat(string appId, string installPath)
    {
        try
        {
            string install = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installPath));
            if (!Directory.Exists(install)) return null;
            var found = new List<string>();
            foreach (var folder in new[] { install }.Concat(Subfolders(install)))
                foreach (var eac in Subfolders(folder).Where(d => Path.GetFileName(d).Equals("EasyAntiCheat", StringComparison.OrdinalIgnoreCase)))
                    found.AddRange(Directory.EnumerateFiles(eac)
                        .Where(f => Path.GetFileName(f).Equals("settings.json", StringComparison.OrdinalIgnoreCase)));
            if (found.Count != 1) return null;

            string? executable = ReadExecutable(found[0]);
            if (string.IsNullOrWhiteSpace(executable) || executable.IndexOf('\0') >= 0) return null;
            string baseDir = Path.GetDirectoryName(Path.GetDirectoryName(found[0]))!;
            string full = Path.GetFullPath(Path.Combine(baseDir, executable.Replace('\\', '/')));
            if (!full.StartsWith(install + "/", StringComparison.Ordinal) ||
                !full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return null;
            return new OfflineEacGame(appId, null, full[(install.Length + 1)..], null, Tested: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>Folders directly inside <paramref name="dir"/>; a link is never followed.</summary>
    static IEnumerable<string> Subfolders(string dir) =>
        Directory.EnumerateDirectories(dir).Where(d => new DirectoryInfo(d).LinkTarget == null);

    static string? ReadExecutable(string settingsJson)
    {
        try
        {
            var bytes = File.ReadAllBytes(settingsJson);
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) bytes = bytes[3..];
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var property in doc.RootElement.EnumerateObject())
                if (property.Name.Equals("executable", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
                    return property.Value.GetString();
            return null;
        }
        catch (JsonException) { return null; }
    }
}
