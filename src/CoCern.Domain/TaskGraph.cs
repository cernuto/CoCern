using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoCern.Contracts;
using CoCern.Domain.State;
using static CoCern.Domain.JsonFields;
using static CoCern.Domain.Replies;
using static CoCern.Domain.TaskDashboardSummary;

namespace CoCern.Domain;

/// <summary>Read-only board relationships. Scheduling depends on prerequisites, never on delegation.</summary>
internal static class TaskGraph
{
    // Fingerprint instructions, not routine progress (criterion results, evidence, blockers and reports).
    private static string Stamp(object value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)).AsSpan(0, 16));

    private static string CriteriaStamp(BoardTask task) => Stamp(TaskInsights.Criteria(task)
        .Select(c => new { id = String(c["id"]), description = String(c["description"]) })
        .OrderBy(c => c.id, StringComparer.Ordinal));

    private static string PacketStamp(BoardTask task) => Stamp(new
    {
        packet = task.Workflow?.Json["packet"], target = task.Workflow?.TargetSessionId,
        prerequisites = task.Workflow?.DependsOn.Order(StringComparer.Ordinal)
    });

    private static string RevisionStamp(BoardTask task) => Stamp(new
    {
        head = task.Workflow?.Json["reviewCommit"], basis = task.Workflow?.Json["reviewBaseCommit"],
        changes = task.Workflow?.Json["changeSet"], commits = task.Workflow?.Json["commits"]
    });

    internal static string ScopeStamp(BoardTask task) => Stamp(new[] { PacketStamp(task), CriteriaStamp(task), RevisionStamp(task) });

    internal static void RecordPickup(BoardState board, BoardTask task)
    {
        task.Json["pickup"] = new JsonObject
        {
            ["standing"] = board.Standing?.Revision ?? 0, ["criteria"] = CriteriaStamp(task),
            ["packet"] = PacketStamp(task), ["revision"] = RevisionStamp(task), ["version"] = task.Version
        };
    }

    internal static bool AssessmentChanged(BoardTask task, JsonNode assessment) =>
        String(assessment["scopeStamp"]) is { } stamp && stamp != ScopeStamp(task);

    private static IEnumerable<string> Warnings(BoardTask task, long? standing)
    {
        if (task.Workflow?.State == "completed")
        {
            if ((task.Json["outcomeHistory"] as JsonArray)?.LastOrDefault() is { } latest
                && JsonNode.DeepEquals(latest["completionVersion"], task.Json["completionVersion"]) && AssessmentChanged(task, latest))
                yield return "Assessment covers an earlier scope";
            yield break;
        }
        if (task.Owner.Length == 0 || task.Json["pickup"] is not JsonObject pickup) yield break;
        if (standing.HasValue && Number(pickup, "standing") != standing) yield return "Standing changed since pickup";
        if (String(pickup["criteria"]) != CriteriaStamp(task)) yield return "Acceptance criteria changed";
        if (String(pickup["packet"]) != PacketStamp(task)) yield return "Assignment or prerequisites changed";
        if (String(pickup["revision"]) != RevisionStamp(task)) yield return "Recorded revisions changed";
    }

    internal static JsonObject DashboardRow(BoardState board, BoardTask task)
    {
        var row = Row(board, task);
        row["staleReasons"] = JsonSerializer.SerializeToNode(Warnings(task, null));
        if (task.Owner.Length != 0 && task.Workflow?.State != "completed" && task.Json["pickup"] is JsonObject pickup)
            row["pickupStanding"] = Number(pickup, "standing");
        // Preserve exact IDs. A large edge list must never turn the dashboard's row into a JSON fragment.
        var remaining = Math.Max(0, RelayLimits.AggregateReplyBytes - ByteSize(row) - RelayLimits.GraphEnvelopeReserve);
        void Add(string field, IEnumerable<string> names)
        {
            var list = new JsonArray();
            foreach (var name in names)
            {
                var cost = JsonSerializer.SerializeToUtf8Bytes(name).Length + 1;
                if (cost > remaining) { row["graphTruncated"] = true; break; }
                remaining -= cost;
                list.Add(name);
            }
            row[field] = list;
        }
        if (task.Workflow is { } workflow)
        {
            Add("unfinished", TaskWorkflow.UnfinishedDependencies(board, workflow));
            Add("dependsOn", workflow.DependsOn);
            Add("resources", workflow.Resources);
        }
        Add("held", Strings(task.ResourceIds));
        return row;
    }

    internal static RelayReply Read(BoardState board, string id, AggregateContext context)
    {
        var args = context.Args;
        var section = Text(args, "section");
        if (args.ContainsKey("sinceRevision")) return Error("InvalidArguments");
        if (args.ContainsKey("snapshotRevision") && Number(args, "snapshotRevision") != board.TaskRevision)
            return Error("DeltaRestartRequired", new { currentRevision = board.TaskRevision });
        var focus = id.Length > 0 ? board.Task(id) : null;
        if (id.Length > 0 && focus is null) return Error("NotFound");
        if (section == "preflight")
            return focus is null ? Error("InvalidArguments", new { required = "taskId" }) : Preflight(board, focus, context);

        var tasks = board.Tasks.OrderBy(t => t.TaskId, StringComparer.Ordinal).ToArray();
        var holders = tasks.Where(t => t.Owner.Length > 0 && t.LeaseUntil > context.Now)
            .SelectMany(t => Strings(t.ResourceIds).Concat(t.Workflow?.Resources ?? []).Select(name => (name, t.TaskId)))
            .ToLookup(p => p.name, p => p.TaskId, StringComparer.Ordinal);
        var standing = board.Standing?.Revision ?? 0;
        string[] Unfinished(BoardTask task) => task.Workflow is { } flow ? TaskWorkflow.UnfinishedDependencies(board, flow) : [];
        IEnumerable<string> Conflicts(BoardTask task) => task.Workflow?.State == "completed" ? [] : (task.Workflow?.Resources ?? []).SelectMany(name => holders[name])
            .Where(other => other != task.TaskId).Distinct(StringComparer.Ordinal);

        // A focus read follows all outstanding dependencies, even across a cycle, and includes direct neighbours.
        var chain = new HashSet<string>(StringComparer.Ordinal);
        var visible = new HashSet<string>(StringComparer.Ordinal);
        if (focus is not null && section == "graph")
        {
            var pending = new Queue<string>();
            pending.Enqueue(id);
            while (pending.TryDequeue(out var key))
            {
                if (!chain.Add(key) || board.Task(key) is not { } current) continue;
                foreach (var dep in Unfinished(current)) pending.Enqueue(dep);
                visible.UnionWith(Conflicts(current));
            }
            visible.UnionWith(chain);
            visible.UnionWith(focus.Workflow?.DependsOn ?? []);
            if (ParentOf(board, focus) is { } parent) visible.Add(parent);
            foreach (var t in tasks)
                if (ParentOf(board, t) == id || t.Workflow?.DependsOn.Contains(id) == true) visible.Add(t.TaskId);
        }

        // Select before projecting. In particular, do not build thousands of rich dashboard rows for each page.
        var selected = tasks.Where(t => section == "graph"
                ? focus is null || visible.Contains(t.TaskId)
                : focus is null ? Warnings(t, standing).Any() : t.TaskId == id)
            .OrderByDescending(t => t.TaskId == id).ThenByDescending(t => chain.Contains(t.TaskId)).ToArray();
        var cursor = (int)Math.Clamp(Number(args, "cursor"), 0, RelayLimits.MaxRecords);
        var limit = (int)Math.Clamp(Number(args, "limit", RelayLimits.DefaultPageSize), 1, RelayLimits.MaxPageSize);
        var items = new JsonArray();
        RelayReply Result() => Ok(new
        {
            items, total = selected.Length, snapshotRevision = board.TaskRevision, standingRevision = standing,
            sampledAt = context.Now, truncated = cursor + items.Count < selected.Length,
            nextCursor = cursor + items.Count < selected.Length ? (int?)(cursor + items.Count) : null
        });
        foreach (var task in selected.Skip(cursor).Take(limit))
        {
            var item = Project(task);
            items.Add(item);
            if (FitsWire(Result(), RelayLimits.AggregateReplyBytes)) continue;
            if (items.Count > 1) { items.RemoveAt(items.Count - 1); break; }
            item["graphTruncated"] = true;
            foreach (var field in new[] { "resourceConflicts", "held", "resources", "dependsOn", "unfinished" })
            {
                item.Remove(field);
                if (FitsWire(Result(), RelayLimits.AggregateReplyBytes)) break;
            }
            break;
        }
        return Result();

        JsonObject Project(BoardTask t)
        {
                var warnings = Warnings(t, standing).ToArray();
                var row = DashboardRow(board, t);
                string[] fields = ["taskId", "title", "version", "parentTaskId", "owner", "leaseUntil", "target", "state",
                    "blockerKind", "blocker", "pendingActions", "dependsOn", "unfinished", "resources", "held", "graphTruncated"];
                var node = new JsonObject();
                foreach (var field in fields)
                    if (row[field] is { } value) node[field] = value.DeepClone();
                node["leaseActive"] = t.Owner.Length > 0 && t.LeaseUntil > context.Now;
                node["onDependencyChain"] = chain.Contains(t.TaskId);
                var conflicting = Conflicts(t).Take(RelayLimits.GraphConflictLimit + 1).ToArray();
                node["resourceConflicts"] = JsonSerializer.SerializeToNode(conflicting.Take(RelayLimits.GraphConflictLimit));
                if (conflicting.Length > RelayLimits.GraphConflictLimit) node["graphTruncated"] = true;
                node["staleReasons"] = JsonSerializer.SerializeToNode(warnings);
                node["pickupVersion"] = t.Json["pickup"]?["version"]?.DeepClone();
                node["pickupStanding"] = t.Json["pickup"]?["standing"]?.DeepClone();
                return node;
        }
    }

    private static RelayReply Preflight(BoardState board, BoardTask task, AggregateContext context)
    {
        var flow = task.Workflow;
        var grant = flow is null ? null : TaskWorkflow.GrantRefusal(board, flow, context.Now);
        var goal = flow is null ? null : GoalAuthority.Problem(board, flow, null, "", context.Now);
        return Ok(new
        {
            taskId = task.TaskId, version = task.Version, state = flow?.State, target = flow?.TargetSessionId,
            blocked = flow is not null && (flow.State != "ready" || flow.BlockerList is not { Count: 0 }),
            unfinished = flow is null ? [] : TaskWorkflow.UnfinishedDependencies(board, flow),
            grantProblem = goal ?? grant?.Code, owner = task.Owner, leased = task.LeaseUntil > context.Now,
            unresolved = TaskActions.HoldsTask(task), resources = flow?.Resources.ToArray() ?? [],
            requireResources = board.RequiresResources, checkedAt = context.Now
        }, task.Version);
    }
}
