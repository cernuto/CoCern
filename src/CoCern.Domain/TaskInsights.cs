using System.Text.Json.Nodes;
using CoCern.Domain.State;
using static CoCern.Domain.Replies;
using static CoCern.Domain.TaskDashboardSummary;

namespace CoCern.Domain;

/// <summary>Read-only projections over tasks still resident on this board. Git runs outside the grain.</summary>
internal static class TaskInsights
{
    internal static IEnumerable<JsonObject> Criteria(BoardTask task) =>
        task.Workflow?.CriterionList?.OfType<JsonObject>() ?? [];

    internal static RelayReply Read(BoardState board, string taskId, JsonObject args)
    {
        if (args.ContainsKey("sinceRevision")) return Error("InvalidArguments");
        switch (String(args["section"]))
        {
            case "delegation" when taskId.Length > 0:
                if (board.Task(taskId) is null) return Error("NotFound");
                return Children(board, taskId, args);
            case "why" when taskId.Length == 0 && TaskReviewHistory.IsCommit(args["factKey"]):
                var sha = String(args["factKey"])!;
                var matches = board.Tasks.OrderByDescending(t => t.UpdatedAt).ThenBy(t => t.TaskId, StringComparer.Ordinal)
                    .Select(t => Match(board, t, sha)).OfType<JsonObject>();
                return WithSummary(board, Page(matches, args), new JsonObject { ["commit"] = sha });
            case "conflicts" when taskId.Length == 0:
                var active = board.Tasks.Where(t => !TaskArchiving.IsFinished(t)).ToArray();
                var ranges = active.OrderByDescending(t => t.UpdatedAt).ThenBy(t => t.TaskId, StringComparer.Ordinal)
                    .Select(Range).OfType<JsonObject>().ToArray();
                // A bounded set of revisions from a single board snapshot, never an arbitrary list of client paths.
                return Ok(new { active = active.Length, eligible = ranges.Length, ranges = ranges.Take(12), boardRevision = board.TaskRevision });
            default: return Error("InvalidArguments");
        }
    }

    private static RelayReply WithSummary(BoardState board, RelayReply page, JsonObject summary)
    {
        var data = JsonNode.Parse(page.DataJson)!.AsObject();
        data["summary"] = summary;
        data["boardRevision"] = board.TaskRevision;
        return Ok(data);
    }

    private static JsonObject? Range(BoardTask task)
    {
        var workflow = task.Workflow?.Json;
        var live = workflow?["changeSet"];
        var review = task.ReportsIfAny?.OfType<JsonObject>().LastOrDefault(r =>
            r["review"] is JsonObject && r["historical"]?.GetValue<bool>() != true)?["review"];
        var baseline = live?["baseCommit"] ?? workflow?["reviewBaseCommit"] ?? review?["baseCommit"];
        if (!TaskReviewHistory.IsCommit(baseline)) return null;
        var head = workflow?["reviewBaseCommit"] is not null ? workflow["reviewCommit"] : review?["commit"];
        if (live is null && !TaskReviewHistory.IsCommit(head)) return null;
        return new JsonObject { ["taskId"] = task.TaskId, ["baseCommit"] = String(baseline),
            ["commit"] = live is null ? String(head) : null, ["branch"] = String(live?["branch"]) };
    }

    private static JsonObject? Match(BoardState board, BoardTask task, string sha)
    {
        bool Matches(JsonNode? node) => sha.Equals(String(node), StringComparison.OrdinalIgnoreCase);
        var evidence = Criteria(task).FirstOrDefault(c => c["source"] is JsonObject s && Matches(s["commit"]));
        var history = TaskReviewHistory.History(task).FirstOrDefault(item => Matches((item["packet"] ?? item)["commit"]));
        var packet = history?["packet"] ?? history;
        var produced = task.Workflow?.Json["commits"] is JsonArray commits && commits.Any(Matches);
        if (!produced && evidence is null && packet is null && !Matches(task.Workflow?.Json["reviewCommit"])) return null;
        var result = Digest(board, task);
        result["association"] = produced ? "Reported implementation" : packet is not null ? "Review report" : evidence is not null ? "Cited evidence" : "Review target";
        result["rationale"] = Clip(String(task.Workflow?.Json["rationale"]));
        result["goal"] = Clip(task.Workflow?.Packet?.Goal);
        result["packetId"] = String(packet?["id"]);
        result["reviewer"] = String(packet?["reviewer"]);
        result["conclusion"] = Clip(String(packet?["conclusion"]));
        result["laterFinding"] = Clip(String(history?["description"]));
        result["evidence"] = Clip(String(evidence?["evidenceRef"]));
        result["authorityRef"] = Clip(task.Workflow?.Packet?.AuthorityRef);
        return result;
    }

    private static JsonObject Digest(BoardState board, BoardTask task)
    {
        var row = Row(board, task);
        return new JsonObject
        {
            ["taskId"] = task.TaskId, ["title"] = String(row["title"]), ["state"] = String(row["state"]),
            ["actor"] = String(row["updatedBy"]) ?? task.Owner, ["milestone"] = String(row["milestone"]),
            ["blocker"] = String(row["blocker"]), ["unfinishedAction"] = String(row["unfinishedAction"])
        };
    }

    private static string? Clip(string? value) => value?.Length > 240 ? value[..240] + "…" : value;

    private static RelayReply Children(BoardState board, string parent, JsonObject args)
    {
        var children = board.Tasks.Where(t => ParentOf(board, t) == parent)
            .OrderBy(t => t.TaskId, StringComparer.Ordinal).ToArray();
        var criteria = children.SelectMany(t => Criteria(t).Select(c => (Task: t.TaskId, Criterion: c))).ToArray();
        // Only compare explicit outcomes for the same question across different children.
        var disputed = criteria.Where(x => String(x.Criterion["result"]) is "passed" or "failed")
            .GroupBy(x => String(x.Criterion["description"])?.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(x => x.Task).Distinct().Count() > 1 && g.Select(x => String(x.Criterion["result"])).Distinct().Count() > 1)
            .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = children.Select(task =>
        {
            var result = Digest(board, task);
            var items = Criteria(task).ToArray();
            var issue = items.FirstOrDefault(c => disputed.Contains(String(c["description"])?.Trim()));
            var open = items.FirstOrDefault(NeedsReview);
            result["disagreement"] = Clip(String(issue?["description"]));
            result["openQuestion"] = Clip(String(open?["description"]));
            result["evidence"] = Clip(String((issue ?? open ?? items.FirstOrDefault())?["evidenceRef"]));
            result["criteria"] = items.Length;
            result["passed"] = items.Count(c => String(c["result"]) == "passed");
            return result;
        });
        return WithSummary(board, Page(rows, args), new JsonObject
        {
            ["completed"] = children.Count(TaskArchiving.IsFinished), ["blocked"] = children.Count(t => t.Workflow?.State == "blocked"),
            ["openCriteria"] = criteria.Count(x => NeedsReview(x.Criterion)), ["disputedCriteria"] = disputed.Count
        });
    }

    private static bool NeedsReview(JsonObject item) =>
        String(item["result"]) != "passed" || String(item["reportedSupport"]) is "partial" or "unsupported";
}
