namespace FlashSearch.Core.Models;

public enum SearchProviderOutcome
{
    Completed,
    TimedOut,
    Cancelled
}

public sealed record SearchProviderMetrics(
    SearchProviderOutcome Outcome,
    int ResultCount,
    double ElapsedMilliseconds);
