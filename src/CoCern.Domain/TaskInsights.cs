using System.Text.Json.Nodes;
using CoCern.Contracts;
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

    private readonly record struct Outcomes(string? FirstTask, bool MultipleTasks, bool Passed, bool Failed)
    {
        public bool Disputed => MultipleTasks && Passed && Failed;

        public Outcomes Include(string task, string result) =>
            new(FirstTask ?? task, MultipleTasks || FirstTask is not null && FirstTask != task,
                Passed || result == "passed", Failed || result == "failed");
    }

    private sealed record CriterionSample(string TaskId, string Description, string[] Words);
    private sealed record CriterionMatch(string Here, string OtherTask, string There, double Score);

    // Keep the exact conflict scan complete. Bound the separate wording comparison and report its coverage.
    private static Dictionary<string, CriterionMatch> CompareCriteria(List<CriterionSample> sample)
    {
        var best = new Dictionary<string, CriterionMatch>(StringComparer.Ordinal);
        for (var i = 0; i < sample.Count; i++)
        {
            var left = sample[i];
            for (var j = i + 1; j < sample.Count; j++)
            {
                var right = sample[j];
                if (left.TaskId == right.TaskId || StringComparer.OrdinalIgnoreCase.Equals(left.Description, right.Description)) continue;
                var score = TextSimilarity.Overlap(left.Words, right.Words);
                if (score < .55 || score <= (best.GetValueOrDefault(left.TaskId)?.Score ?? 0)) continue;
                best[left.TaskId] = new(left.Description, right.TaskId, right.Description, score);
            }
        }
        return best;
    }

    private static RelayReply Children(BoardState board, string parent, JsonObject args)
    {
        var children = board.Tasks.Where(t => ParentOf(board, t) == parent)
            .OrderBy(t => t.TaskId, StringComparer.Ordinal).ToArray();
        var outcomes = new Dictionary<string, Outcomes>(StringComparer.OrdinalIgnoreCase);
        var sample = new List<CriterionSample>();
        var descriptions = 0;
        // Missing descriptions form their own group, distinct from empty text.
        var missing = default(Outcomes);
        var openCriteria = 0;
        foreach (var child in children)
        {
            var taken = 0;
            foreach (var item in Criteria(child))
            {
                var text = String(item["description"])?.Trim();
                if (!string.IsNullOrEmpty(text))
                {
                    descriptions++;
                    if (sample.Count < 96 && taken < 8 && TextSimilarity.Tokens(text) is { Length: >= 2 and <= 32 } words)
                    {
                        sample.Add(new(child.TaskId, text, words));
                        taken++;
                    }
                }
                if (NeedsReview(item)) openCriteria++;
                var result = String(item["result"]);
                if (result is not ("passed" or "failed")) continue;
                if (text is not null)
                    outcomes[text] = outcomes.GetValueOrDefault(text).Include(child.TaskId, result);
                else
                    missing = missing.Include(child.TaskId, result);
            }
        }
        bool Disputed(JsonObject item) => String(item["description"])?.Trim() is { } description
            ? outcomes.GetValueOrDefault(description).Disputed : missing.Disputed;
        var matches = CompareCriteria(sample);
        var rows = children.Select(task =>
        {
            var result = Digest(board, task);
            var items = Criteria(task).ToArray();
            var issue = items.FirstOrDefault(Disputed);
            var open = items.FirstOrDefault(NeedsReview);
            result["disagreement"] = Clip(String(issue?["description"]));
            result["openQuestion"] = Clip(String(open?["description"]));
            result["evidence"] = Clip(String((issue ?? open ?? items.FirstOrDefault())?["evidenceRef"]));
            result["criteria"] = items.Length;
            result["passed"] = items.Count(c => String(c["result"]) == "passed");
            if (matches.TryGetValue(task.TaskId, out var match))
                result["similarCriterion"] = new JsonObject
                {
                    ["description"] = Clip(match.Here), ["taskId"] = match.OtherTask,
                    ["otherDescription"] = Clip(match.There), ["overlapPercent"] = (int)Math.Round(match.Score * 100)
                };
            return result;
        });
        return WithSummary(board, Page(rows, args), new JsonObject
        {
            ["completed"] = children.Count(TaskArchiving.IsFinished), ["blocked"] = children.Count(t => t.Workflow?.State == "blocked"),
            ["openCriteria"] = openCriteria, ["disputedCriteria"] = outcomes.Values.Count(o => o.Disputed) + (missing.Disputed ? 1 : 0),
            ["comparedDescriptions"] = sample.Count, ["descriptions"] = descriptions
        });
    }

    private static bool NeedsReview(JsonObject item) =>
        String(item["result"]) != "passed" || String(item["reportedSupport"]) is "partial" or "unsupported";
}
