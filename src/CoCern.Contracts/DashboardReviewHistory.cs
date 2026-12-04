namespace CoCern.Contracts.Dashboard;

public sealed record DashboardReviewHistoryPage(long Version, DashboardReviewEntry[] Items, int? NextCursor);
public sealed record DashboardReviewEntry(string PacketId, string? BaseCommit, string Commit, string Source, string? Reviewer,
    string? RecordedAt, string? Conclusion, string? FindingId, string? Description, string? Presence, string? Evidence,
    string? FindingReporter, string? FindingRecordedAt);
public sealed record DashboardPinnedDiff(string Status, string? Patch);
