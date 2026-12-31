namespace GeminiQuotaOverlay;

public enum QuotaStateStatus
{
    Idle,
    Loading,
    Ready,
    Refreshing,
    CachedWithError,
    LoginRequired
}

public sealed record QuotaPoolSnapshot(
    string PoolType,
    double PercentageUsed,
    double RemainingRatio,
    DateTimeOffset? WindowRefreshesAtLocal);

public sealed record QuotaSnapshot(
    QuotaPoolSnapshot? FiveHourly,
    QuotaPoolSnapshot? Weekly,
    DateTimeOffset? LastSuccessLocal,
    QuotaStateStatus Status,
    string? StatusNote = null,
    bool HasExtraUsageActive = false)
{
    public static readonly QuotaSnapshot Initial = new(
        FiveHourly: null,
        Weekly: null,
        LastSuccessLocal: null,
        Status: QuotaStateStatus.Idle,
        StatusNote: null,
        HasExtraUsageActive: false);

    public bool HasAnyData => FiveHourly is not null || Weekly is not null;
}
