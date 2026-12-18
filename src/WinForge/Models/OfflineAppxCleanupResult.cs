namespace WinForge.Models;

public sealed record OfflineAppxCleanupResult(
    int ProfilesScheduled,
    IReadOnlyList<string> ProfilesSkipped);
