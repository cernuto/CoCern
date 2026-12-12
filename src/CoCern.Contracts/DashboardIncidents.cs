namespace CoCern.Contracts.Dashboard;

public sealed record DashboardIncidentReport(
    int Samples, bool Truncated, int TotalGroups, DashboardIncident[] Groups, DashboardShadowRule[] Rules);

public sealed record DashboardIncident(
    string RepositoryId, string Cause, string Recommendation, int Occurrences, int Open, int Chats, int Tasks,
    DateTimeOffset FirstSeen, DateTimeOffset LastSeen, DateTimeOffset? RecoveredAt, DashboardIncidentTask[] Examples)
{
    public DashboardRecoveryExample[] Recoveries { get; init; } = [];
}

public sealed record DashboardRecoveryExample(string Match, string Cause, DateTimeOffset At, string Observation, DashboardIncidentTask? Task);

public sealed record DashboardIncidentTask(string BoardId, string TaskId);

public sealed record DashboardShadowRule(string Name, int Consistent, int Counterexamples, int Pending);
