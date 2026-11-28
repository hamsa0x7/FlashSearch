namespace FlashSearch.Core.Models;

public enum IndexStateKind
{
    Idle,
    LoadedSnapshot,
    CatchingUp,
    Rebuilding,
    Ready,
    Error
}

public sealed record SearchIndexProgress(
    string RootPath,
    int FilesIndexed,
    int FoldersScanned,
    int SkippedEntries,
    bool IsComplete,
    string? ErrorMessage = null,
    IndexStateKind State = IndexStateKind.Idle,
    string? Reason = null);
