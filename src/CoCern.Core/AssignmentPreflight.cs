using System.Text.Json.Nodes;
using CoCern.Contracts;
using CoCern.Domain;
using CoCern.Domain.Messages;
using static CoCern.Domain.JsonFields;
using static CoCern.Domain.Replies;

namespace CoCern.Core;

/// <summary>Advisory only. Never calls a mutation or impersonates the proposed worker.</summary>
internal sealed class AssignmentPreflight(Aggregates aggregates, ClaimComposer claims, MessageTools messages)
{
    public async Task<RelayReply> ReadAsync(RelayCall call, CancellationToken token)
    {
        var args = call.Args;
        var caller = call.Caller;
        var repository = Text(args, "repositoryId");
        var scope = new JsonObject { ["repositoryId"] = repository };
        var task = await aggregates.Board(caller, RelayTools.TaskGet, args);
        if (!task.Ok) return task;
        var facts = Aggregates.Parse(task);
        var status = await aggregates.Control(caller, RelayTools.GetStatus, scope);
        if (!status.Ok) return status;
        var directory = await messages.DirectoryAsync(scope, token);
        if (!directory.Ok) return directory;
        var listed = Aggregates.Parse(directory);
        var selected = Text(args, "factKey");
        var candidates = (listed["items"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(c => Text(c, "repositoryId") == repository && Text(c, "relaySessionId").Length > 0)
            .Where(c => selected.Length == 0 || Text(c, "relaySessionId") == selected)
            .OrderBy(c => Text(c, "relaySessionId"), StringComparer.Ordinal).ToArray();
        var cursor = (int)Math.Clamp(Number(args, "cursor"), 0, RelayLimits.MaxRecords);
        var limit = (int)Math.Clamp(Number(args, "limit", RelayLimits.PreflightPageSize), 1, RelayLimits.PreflightPageSize);
        var paused = Flag(Aggregates.Parse(status), "paused");
        var items = new JsonArray();
        var probes = 0;
        var resources = Strings(facts["resources"]).Distinct(StringComparer.Ordinal).ToArray();
        var unfinished = Strings(facts["unfinished"]).ToArray();
        var target = Text(facts, "target");
        foreach (var candidate in candidates.Skip(cursor).Take(limit))
        {
            token.ThrowIfCancellationRequested();
            var session = Text(candidate, "relaySessionId");
            var machine = Text(candidate, "machineId");
            var reasons = new List<string>();
            var unknown = new List<string>();
            if (paused) reasons.Add("Dispatch paused");
            if (Flag(facts, "blocked")) reasons.Add("Workflow is not ready");
            if (target.Length > 0 && target != session) reasons.Add("Targeted to another chat");
            if (unfinished.Length > 0) reasons.Add("Unfinished prerequisites");
            if (Text(facts, "grantProblem") is { Length: > 0 } problem)
            {
                if (problem == "participant") unknown.Add("Goal membership");
                else reasons.Add("Authority check failed · " + problem);
            }
            var owned = Flag(facts, "leased") && Text(facts, "owner") == session;
            if (!owned && (Flag(facts, "leased") || Flag(facts, "unresolved"))) reasons.Add("Task held");
            if (!Flag(candidate, "reachable")) unknown.Add("Direct wake");
            JsonObject? settings = null;
            if (session == call.ActingSessionId) settings = call.ActorSession?["toolSettings"] as JsonObject;
            else if (caller.IsAdministrator)
            {
                var result = await aggregates.Call(AggregateKinds.Session, session, caller, SessionToolSettings.ReadOperation, scope);
                if (result.Ok) settings = Aggregates.Parse(result);
            }
            if (settings is null || Text(settings, "profile").Length == 0) unknown.Add("Chat tool profile");
            else if (!SessionToolProfiles.Allows(Text(settings, "profile"), RelayTools.TaskClaim, false)) reasons.Add("Profile excludes task_claim");
            var busy = new List<string>();
            var unregistered = new List<string>();
            foreach (var resource in resources)
            {
                token.ThrowIfCancellationRequested();
                if (machine.Length == 0) { unknown.Add("Resource aliases on this PC"); break; }
                if (++probes > RelayLimits.PreflightProbeLimit) { unknown.Add("Resource check limit reached"); break; }
                var resolved = await claims.ResolveForSession(caller, scope, candidate, resource);
                if (!resolved.Ok)
                {
                    if (resolved.Code == RelayErrorCodes.ResourceUnknown) unregistered.Add(resource);
                    else unknown.Add("Resource resolution");
                    continue;
                }
                var id = Text(Aggregates.Parse(resolved), "resourceId");
                var probe = await aggregates.Request(id, caller, new ClaimStateQuery(repository, session));
                if (!probe.Ok) unknown.Add("Lock availability");
                else if (Flag(Aggregates.Parse(probe), "busy")) busy.Add(resource);
            }
            if (busy.Count != 0) reasons.Add("Resource busy");
            if (unregistered.Count != 0)
            {
                if (Flag(facts, "requireResources")) reasons.Add("Unregistered resource");
                else unknown.Add("Unregistered resource");
            }
            var item = System.Text.Json.JsonSerializer.SerializeToNode(new
            {
                sessionId = session, label = Text(candidate, "label"), machineId = machine,
                status = reasons.Count > 0 ? "blocked" : unknown.Count > 0 ? "unconfirmed" : owned ? "owns" : "candidate",
                reachable = Flag(candidate, "reachable"), reasons, unknown = unknown.Distinct(), busy, unregistered
            });
            items.Add(item);
            if (!FitsWire(Result(), RelayLimits.AggregateReplyBytes))
            {
                items.RemoveAt(items.Count - 1);
                if (items.Count == 0) return Error(RelayErrorCodes.PayloadTooLarge);
                break;
            }
        }
        return Result();

        RelayReply Result() => Ok(new
        {
            taskId = Text(facts, "taskId"), taskVersion = task.Version, checkedAt = facts["checkedAt"], paused, unfinished,
            items, total = candidates.Length, directoryTruncated = Flag(listed, "truncated"),
            nextCursor = cursor + items.Count < candidates.Length ? (int?)(cursor + items.Count) : null,
            advisory = "No reservation. Verify local tools, device access and authority. The actual claim rechecks availability."
        }, task.Version);
    }
}
