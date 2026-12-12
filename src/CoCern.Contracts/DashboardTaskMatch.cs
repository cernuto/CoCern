namespace CoCern.Contracts.Dashboard;

// Use the same candidates, evidence and tie breakers for dashboard and operator requests.
public sealed record DashboardTaskMatch(DashboardBoardRow Task, double Score, string Reason)
{
    private static DashboardTaskMatch? Compare(DashboardBoardRow task, string? title, string? target)
    {
        var sameTarget = !string.IsNullOrWhiteSpace(target) && target == task.TaskTarget;
        var sameTitle = !string.IsNullOrWhiteSpace(title) &&
            string.Equals(title.Trim(), task.Title?.Trim(), StringComparison.OrdinalIgnoreCase);
        var similarity = sameTitle ? 1 : TextSimilarity.Score(title, task.Title);
        if (sameTarget)
            return new(task, .75 + .25 * similarity, sameTitle ? "Same target and title" : "Same target");
        if (sameTitle) return new(task, 1, "Same title");
        return similarity >= .45 ? new(task, similarity, $"Title similarity {similarity:P0}") : null;
    }

    public static IOrderedEnumerable<DashboardTaskMatch> Duplicates(IEnumerable<DashboardBoardRow> tasks, string title) =>
        tasks.Select(row => Compare(row, title, null)).OfType<DashboardTaskMatch>().OrderByDescending(m => m.Score)
            .ThenBy(m => m.Task.WorkflowState == "completed").ThenByDescending(m => m.Task.UpdatedAt)
            .ThenBy(m => m.Task.TaskId, StringComparer.Ordinal);

    public sealed record Candidate(DashboardSession Chat, bool Busy, int Active, int Total, int Related, DashboardTaskMatch? Best, int Assessed, int Accepted);

    public static Candidate[] RankCandidates(IEnumerable<DashboardBoardRow> tasks, DashboardBoardRow row,
        IEnumerable<DashboardSession> chats, string repository, DateTimeOffset now)
    {
        var active = tasks.Where(t => !string.IsNullOrEmpty(t.Owner) && t.LeaseUntil > now).ToLookup(t => t.Owner);
        var history = tasks.Where(t => t.WorkflowState == "completed" && !string.IsNullOrEmpty(t.CompletedBySessionId)).ToLookup(t => t.CompletedBySessionId);
        return chats.Where(c => c.RepositoryId == repository && !c.IncarnationMismatch && c.Reachable && c.RouteFreshUntil > now)
            .Select(chat =>
            {
                var previous = history[chat.SessionId].ToArray();
                var matches = previous.Select(t => Compare(t, row.Title, row.TaskTarget)).OfType<DashboardTaskMatch>().ToArray();
                var reviewed = previous.Where(t => t.Assessment is { Correction: not "unassessed" }).ToArray();
                return new Candidate(chat, chat.TurnPhase == "working" && chat.TurnObservedAt >= now.AddMinutes(-15),
                    active[chat.SessionId].Count(), previous.Length, matches.Length, matches.MaxBy(m => m.Score), reviewed.Length,
                    reviewed.Count(t => t.Assessment!.Correction == "accepted_unchanged"));
            })
            .OrderBy(c => c.Busy).ThenBy(c => c.Active).ThenByDescending(c => c.Best?.Score ?? 0).ThenByDescending(c => c.Related)
            .ThenByDescending(c => (c.Accepted + 1.0) / (c.Assessed + 2.0))
            .ThenBy(c => c.Chat.UnreadMessages ?? int.MaxValue).ThenBy(c => c.Chat.SessionId, StringComparer.Ordinal).ToArray();
    }
}
