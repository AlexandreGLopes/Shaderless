namespace Shaderless.Core.Pipelines;

public record CompilationProgress(
    string GameId,
    string GameName,
    int ProcessedShaders,
    int TotalShaders,
    double Percentage,
    string CurrentAction,
    bool IsComplete,
    bool Failed,
    string? ErrorMessage,
    int FailedShaders = 0,
    bool CacheVerified = false,
    bool NotApplied = false,   // compiled apart, and the game's cache doesn't have it all yet
    bool Stopped = false       // cancelled or declined: nothing failed
);

/// <summary>Asked before a re-compile of very many pipelines.</summary>
/// <param name="Estimate">"about 3 hours", from the last measured speed; null when there is none yet.</param>
public sealed record LargeCompileRequest(string GameId, string GameName, int Count, string? Estimate);

