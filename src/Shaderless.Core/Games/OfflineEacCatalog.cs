namespace Shaderless.Core.Games;

/// <summary>One game tested on Linux that opens without EasyAntiCheat (docs/offline-eac-session.md, 5.2). Paths use '/':
/// <paramref name="Launcher"/> and <paramref name="Exe"/> from the install folder, <paramref name="Saves"/> from the
/// prefix's drive_c/users/steamuser.</summary>
public sealed record OfflineEacGame(string AppId, string Launcher, string Exe, string Saves)
{
    public string ExeName => Exe[(Exe.LastIndexOf('/') + 1)..];
    public string ExeRelativeDir => Exe.Contains('/') ? Exe[..Exe.LastIndexOf('/')] : "";
}

/// <summary>Fixed list in code. Upstream's offline-eac.json is deliberately not used.</summary>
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
