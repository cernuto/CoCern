using CoCern.Contracts;
using CoCern.Contracts.Dashboard;

namespace CoCern.Dashboard.Components;

/// <summary>Advisory comparisons over the rows already visible on the selected board.</summary>
internal sealed record TaskMatch(DashboardBoardRow Task, double Score, string Reason)
{
    internal static TaskMatch? Compare(DashboardBoardRow task, string? title, string? target)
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
}
