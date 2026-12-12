namespace CoCern.Contracts.Dashboard;

public sealed record DashboardIncidentReport(
    int Samples, bool Truncated, int TotalGroups, DashboardIncident[] Groups, DashboardShadowRule[] Rules);

public sealed record DashboardIncident(
    string RepositoryId, string Cause, string Recommendation, int Occurrences, int Open, int Chats, int Tasks,
    DateTimeOffset FirstSeen, DateTimeOffset LastSeen, DateTimeOffset? RecoveredAt, DashboardIncidentTask[] Examples);

public sealed record DashboardIncidentTask(string BoardId, string TaskId);

public sealed record DashboardShadowRule(string Name, int Consistent, int Counterexamples, int Pending);
