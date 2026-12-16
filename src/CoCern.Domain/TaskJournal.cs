using System.Globalization;
using System.Text.Json.Nodes;
using CoCern.Contracts;
using CoCern.Domain.State;
using static CoCern.Domain.Replies;
using static CoCern.Domain.TaskDashboardSummary;

namespace CoCern.Domain;

/// <summary>Keep transitions that are otherwise overwritten. Reuse reports, messages and reviews for everything else.</summary>
internal static class TaskJournal
{
    internal const string Key = "timeline";
    private static string? Clip(string? text, int max = 220) => text?.Length > max ? text[..max] + "…" : text;
    private static string? Value(JsonNode? obj, string key) => obj is JsonObject item ? String(item[key]) : null;

    internal static void Record(BoardTask task, string? before, AggregateContext context)
    {
        var prior = before is null ? null : new BoardTask(JsonNode.Parse(before)!.AsObject());
        var actor = context.SessionId;
        var now = context.Now;
        var flow = task.Workflow;
        if (prior is null) Append(task, now, "work", "Created", actor, flow?.Packet?.Goal ?? String(task.FactsIfAny?["title"]));
        if (task.ClaimGeneration != (prior?.ClaimGeneration ?? 0) && task.Owner.Length > 0)
            Append(task, now, "claim", "Claim acquired", task.Owner, $"Generation {task.ClaimGeneration} · {string.Join(", ", task.ClaimedResources)}");
        else if (prior?.Owner is { Length: > 0 } owner && task.Owner.Length == 0)
            Append(task, now, "claim", "Claim released", owner, $"Generation {task.ClaimGeneration}");
        if (flow is not null && (flow.State != prior?.Workflow?.State ||
            flow.State == "blocked" && !JsonNode.DeepEquals(flow.BlockerList, prior?.Workflow?.BlockerList)))
        {
            var reason = flow.State == "blocked" ? Value(flow.BlockerList?.FirstOrDefault(), "summary")
                : String(flow.Json["recheckEvidenceRef"]) ?? String(flow.Json["reportedOutcome"]) ?? flow.Packet?.Goal;
            Append(task, now, "work", flow.State, actor, reason);
        }
        if (task.Json["handoff"] is JsonObject handoff && !JsonNode.DeepEquals(handoff, prior?.Json["handoff"]))
            Append(task, now, "handoff", handoff["receipt"] is null ? "Checkout published" : "Receipt recorded", actor, String(handoff["nextStep"]));
        if (prior is not null && context.Operation == RelayTools.TaskUpdate && flow?.State == prior.Workflow?.State &&
            !JsonNode.DeepEquals(flow?.CriterionList, prior.Workflow?.CriterionList))
            Append(task, now, "work", "Criteria updated", actor, Progress(task));
    }

    internal static void Append(BoardTask task, DateTimeOffset at, string kind, string label, string? actor, string? detail)
    {
        var journal = (task.Json[Key] ??= new JsonObject()).AsObject();
        var events = (journal["events"] ??= new JsonArray()).AsArray();
        events.Add(Entry(at, kind, label, actor, Clip(detail, 150), kind == "handoff" ? "handoff" : "workflow"));
        Trim(journal, events);
    }

    internal static void Trim(JsonObject journal, JsonArray events)
    {
        while (events.Count > RelayLimits.TaskHistoryTransitions || events.ToJsonString().Length > RelayLimits.TaskHistoryTransitionChars)
        {
            events.RemoveAt(0);
            journal["trimmed"] = true;
        }
    }

    private static JsonObject Entry(DateTimeOffset at, string kind, string label, string? actor, string? detail, string section) =>
        new() { ["at"] = at.ToUniversalTime().ToString("O"), ["kind"] = kind, ["label"] = label, ["actor"] = actor,
            ["detail"] = Clip(detail, 480), ["section"] = section };

    private static IEnumerable<JsonObject> Rows(BoardTask task, JsonNode? journal)
    {
        if (journal?["events"] is JsonArray events)
            foreach (var item in events.OfType<JsonObject>()) yield return item;
        foreach (var action in task.ActionRecords.Concat(task.AttemptHistoryIfAny?.OfType<JsonObject>().Select(x => new TaskAction(x)) ?? []))
            yield return Entry(action.StartedAt, "action", "Action started", action.SessionId,
                $"{action.ActionId} · attempt {action.Attempt} · {string.Join(", ", action.Resources)}", "actions");
        foreach (var report in task.ReportsIfAny?.OfType<JsonObject>() ?? [])
        {
            var body = report["report"];
            var detail = String(body) ?? Value(body, "summary") ?? Value(report["review"], "conclusion");
            yield return Entry(new TaskReport(report).At, "action", $"Action {String(report["outcome"])}",
                String(report["sessionId"]) ?? String(report["author"]), $"{String(report["actionId"])} · {detail}", "reports");
        }
        foreach (var message in task.MessagesIfAny?.OfType<JsonObject>() ?? [])
            yield return Entry(new TaskMessage(message).At, "message", "Message", String(message["author"]), String(message["text"]), "messages");
        foreach (var item in TaskReviewHistory.History(task))
        {
            if (!DateTimeOffset.TryParse(item["recordedAt"]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) continue;
            yield return Entry(at, "review", item["findingId"] is null ? "Review" : "Follow-up",
                String(item["reviewer"]) ?? String(item["reporter"]),
                $"{String((item["packet"] ?? item)["commit"])} · {String(item["description"]) ?? String(item["conclusion"])}", "reviewHistory");
        }
        foreach (var item in (task.Json["outcomeHistory"] as JsonArray)?.OfType<JsonObject>() ?? [])
            if (DateTimeOffset.TryParse(item["at"]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                yield return Entry(at, "review", "Outcome reviewed", String(item["actor"]),
                    $"{String(item["outcome"])} · {String(item["correction"])} · {String(item["reason"])}", "outcomes");
    }

    internal static RelayReply Timeline(BoardTask task, JsonObject args, string? history)
    {
        var filter = String(args["factKey"]);
        if (filter is not (null or "" or "work" or "claim" or "action" or "message" or "review" or "handoff"))
            return Error("InvalidArguments");
        var journal = history is null ? task.Json[Key] : JsonNode.Parse(history);
        var rows = Rows(task, journal).Where(x => string.IsNullOrEmpty(filter) || String(x["kind"]) == filter)
            .OrderByDescending(x => String(x["at"]), StringComparer.Ordinal);
        var page = JsonNode.Parse(Page(rows, args).DataJson)!.AsObject();
        page["earlierTransitionsOmitted"] = journal?["trimmed"]?.GetValue<bool>() == true;
        return Ok(page, task.Version);
    }

    private static string Progress(BoardTask task)
    {
        var criteria = TaskInsights.Criteria(task).ToArray();
        return $"{criteria.Count(c => String(c["result"]) == "passed")} of {criteria.Length} criteria passed";
    }

    internal static string? Pending(IReadOnlyList<TaskHistoryWrite> writes, JsonObject args)
    {
        // Pure-domain callers can read their own staged changes before a storage commit.
        if (writes.Count == 0 || String(args["section"]) is not ("timeline" or "replay")) return null;
        string? document = null;
        foreach (var write in writes)
            if (write.TaskId == String(args["taskId"]) && write.RepositoryId == String(args["repositoryId"]))
                document = write.Merge(document);
        return document;
    }

    internal static TaskHistoryWrite Capture(string repository, BoardTask task, DateTimeOffset now)
    {
        // On the first change after an upgrade this includes all retained legacy transitions.
        var events = task.Json[Key]?.ToJsonString();
        task.Json.Remove(Key);
        var answers = task.Json[BoardTask.HumanAnswersKey] as JsonObject;
        var questions = task.Workflow?.BlockerList?.OfType<JsonObject>()
            .Where(b => String(b["kind"]) == "human_decision").ToArray() ?? [];
        var outstanding = task.ActionRecords.Where(TaskActions.IsUnresolved).OrderBy(a => a.TrackedAt).ToArray();
        var resources = task.ClaimedResources.ToArray();
        var last = task.ReportsIfAny?.OfType<JsonObject>().LastOrDefault();
        var snapshot = System.Text.Json.JsonSerializer.Serialize(new
        {
            at = now.ToUniversalTime().ToString("O"), version = task.Version, revision = task.ChangeRevision,
            state = task.Workflow?.State, goal = Clip(task.Workflow?.Packet?.Goal ?? String(task.FactsIfAny?["title"])),
            progress = Progress(task), owner = task.Owner, leaseUntil = task.LeaseUntilText, generation = task.ClaimGeneration,
            resources = resources.Take(3), resourceCount = resources.Length,
            blocker = Clip(Value(task.Workflow?.BlockerList?.FirstOrDefault(), "summary")),
            decision = Clip(String(task.Workflow?.Json["rationale"])), decisionCount = questions.Length,
            pendingDecisions = questions.Count(q => answers?[String(q["id"]) ?? ""] is null),
            decisions = questions.Take(3).Select(q => new { question = Clip(String(q["summary"])), answer = String(answers?[String(q["id"]) ?? ""]) }),
            lastReport = Clip(String(last?["report"]) ?? Value(last?["report"], "summary") ?? Value(last?["review"], "conclusion")),
            reviewCommit = String(task.Workflow?.Json["reviewCommit"]) ?? Value(last?["review"], "commit"),
            pending = outstanding.Length, stranded = outstanding.Count(TaskActions.IsStranded),
            actions = outstanding.Take(3).Select(a => new { id = a.ActionId, attempt = a.Attempt, status = a.Status, restoration = a.Restoration })
        });
        return new(repository, task.TaskId, events, snapshot);
    }

    internal static RelayReply Replay(BoardTask task, JsonObject args, string? history)
    {
        var input = String(args["factKey"]);
        var cutoff = DateTimeOffset.MaxValue;
        if (args["factKey"] is not null && input is null ||
            !string.IsNullOrEmpty(input) && !DateTimeOffset.TryParseExact(input,
            ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mmK"], CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out cutoff))
            return Error("InvalidArguments", new { field = "factKey", expected = "ISO 8601 timestamp" });
        var document = history is null ? null : JsonNode.Parse(history);
        var frames = document?["frames"] as JsonArray;
        var instant = cutoff.ToUniversalTime().ToString("O");
        // A clock tick may cover several revisions. An as-of read includes the last one at that instant.
        var retained = frames?.OfType<JsonObject>()
            .OrderByDescending(x => String(x["at"]), StringComparer.Ordinal)
            .ThenByDescending(x => x["revision"]!.GetValue<long>())
            .DistinctBy(x => String(x["at"])).ToArray() ?? [];
        var index = Array.FindIndex(retained, f => string.CompareOrdinal(String(f["at"]), instant) <= 0);
        var frame = index >= 0 ? retained[index] : null;
        return Ok(new
        {
            taskId = task.TaskId, snapshot = frame, available = frame is not null, retained = retained.Length,
            earliest = retained.LastOrDefault()?["at"], latest = retained.FirstOrDefault()?["at"],
            previous = index >= 0 && index + 1 < retained.Length ? retained[index + 1]["at"] : null,
            next = index > 0 ? retained[index - 1]["at"] : index < 0 ? retained.LastOrDefault()?["at"] : null,
            earlierSnapshotsOmitted = document?["expired"]?.GetValue<bool>() == true,
            caution = frame is null ? "No retained snapshot at or before this time."
                : "Recorded at the last change by this time. Claims may have expired. Lists show up to three entries. Verify live state before acting."
        }, task.Version);
    }

    // A projection of committed task state survives a lost worker even when it could not publish a final handoff.
    internal static RelayReply Checkpoint(BoardTask task)
    {
        var workflow = task.Workflow;
        var handoff = task.Json["handoff"];
        var outstanding = task.ActionRecords.Where(TaskActions.IsUnresolved).OrderBy(a => a.TrackedAt).ToArray();
        var nextCriterion = TaskInsights.Criteria(task).FirstOrDefault(c => String(c["result"]) != "passed");
        var last = task.ReportsIfAny?.OfType<JsonObject>().LastOrDefault();
        var review = last?["review"];
        var checkout = handoff?["checkout"];
        var next = outstanding.FirstOrDefault() is { } first ? $"Reconcile {first.ActionId} attempt {first.Attempt} before further work."
            : workflow?.State == "completed" ? "Completed. No active work."
            : Value(workflow?.BlockerList?.FirstOrDefault(), "recheckCondition") ??
              (handoff?["receipt"] is null ? String(handoff?["nextStep"]) : null)
                ?? String(nextCriterion?["description"]) ?? "Check current scope with the Manager.";
        return Ok(new
        {
            taskId = task.TaskId, version = task.Version, state = workflow?.State, updatedAt = task.UpdatedAtText,
            goal = Clip(workflow?.Packet?.Goal ?? String(task.FactsIfAny?["title"])), progress = Progress(task),
            owner = task.Owner, leaseUntil = task.LeaseUntilText, stranded = outstanding.Count(TaskActions.IsStranded),
            blocker = Clip(Value(workflow?.BlockerList?.FirstOrDefault(), "summary")),
            nextStep = Clip(next), lastReport = Clip(String(last?["report"]) ?? Value(last?["report"], "summary") ?? Value(review, "conclusion")),
            decision = Clip(String(workflow?.Json["rationale"])), contextRef = String(handoff?["contextRef"]),
            observedBranch = Clip(Value(checkout, "branch")), observedMachine = Clip(Value(checkout, "machine")),
            reviewCommit = String(workflow?.Json["reviewCommit"]) ?? Value(review, "commit"),
            implementation = (workflow?.Json["commits"] as JsonArray)?.TakeLast(3).Select(String).ToArray(),
            observedCommit = Value(checkout, "commit"), observedAt = checkout?["observedAt"],
            dirty = checkout?["dirty"], localOnly = Clip(Value(checkout, "localOnly")),
            pending = outstanding.Length, actions = outstanding.Take(3).Select(a => new { id = a.ActionId, attempt = a.Attempt, status = a.Status, restoration = a.Restoration }),
            caution = "Historical observations only. Verify the checkout, read all outstanding attempts, then confirm authority and acquire the complete claim."
        }, task.Version);
    }
}
