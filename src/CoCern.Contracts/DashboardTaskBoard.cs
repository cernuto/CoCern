namespace CoCern.Contracts.Dashboard;

public sealed record DashboardBoardRow(string TaskId, long Version, string? Owner, bool LeaseActive,
    bool? UnresolvedActions, string? WorkflowState, bool Archived, DateTimeOffset? LeaseUntil = null,
    string? Title = null, string? Milestone = null, string? UpdatedBy = null, DateTimeOffset? UpdatedAt = null,
    string? BlockerKind = null, string? Blocker = null, string? NextActor = null, string? ParentTaskId = null,
    DashboardReview? Review = null, bool HumanDecisionsAnswered = false, int AnswersRecorded = 0, int AnswersQueued = 0, int AnswersFailed = 0,
    DateTimeOffset? ReviewedAt = null, DateTimeOffset? LastResumedAt = null, string? UnfinishedAction = null, DateTimeOffset? CompletedAt = null,
    bool ProviderRejected = false, string? ReportedOutcome = null, string? CompletedBySessionId = null,
    DashboardTaskAssessment? Assessment = null, string? TaskTarget = null,
    string[]? Prerequisites = null, string[]? UnfinishedPrerequisites = null, string[]? RequiredResources = null,
    string[]? HeldResources = null, string[]? StaleReasons = null, string[]? ResourceConflicts = null,
    bool GraphTruncated = false, long? PickupStanding = null);

public sealed record DashboardTaskAssessment(string Outcome, string Correction, string Reason, string Actor, string At);

public sealed record DashboardTaskOutcomeRequest(string RepositoryId, string BoardId, string TaskId, long TaskVersion,
    string Outcome, string Correction, string Reason, string RequestId);

public sealed record DashboardReview(string Commit, int? PullRequest, string Branch, string Reviewer, string Conclusion);
public sealed record DashboardReportPage(long Version, string[] Reports, int? NextCursor);
public sealed record DashboardRevisionComparison(string? PullRequestUrl, int? NewerCommits);

public sealed record DashboardBoardPage(long Revision, int? NextCursor, DashboardBoardRow[] Items, bool Restart = false,
    DateTimeOffset? SampledAt = null, long? StandingRevision = null);
