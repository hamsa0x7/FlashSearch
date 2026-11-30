namespace FlashSearch.Core.Services;

public sealed record FileSystemSearchEngineOptions
{
    public IReadOnlyList<string>? InitialRoots { get; init; }
    public bool LoadPersistedRoots { get; init; } = true;
    public bool UseWindowsSearch { get; init; } = true;
    public bool UseNtfsMft { get; init; } = true;
    public bool EnableWatchers { get; init; } = true;
    public bool EnableIndexSnapshot { get; init; } = true;
    public bool RescanOnSnapshotLoad { get; init; }
    public bool EnableStartupCheckpoints { get; init; } = true;
    public bool EnableOfflineCatchUp { get; init; } = true;
    public string? SnapshotPath { get; init; }
    public string? IndexDirectory { get; init; }
}
