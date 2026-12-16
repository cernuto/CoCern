using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoCern.Contracts;
using CoCern.Contracts.Dashboard;
using CoCern.Core;
using CoCern.Domain;
using Microsoft.AspNetCore.SignalR;

namespace CoCern.Host.Dashboard;

internal sealed class DashboardBoardHub(DashboardBoardNotifier boards, IRelayApplication application) : Hub
{
    public Task<string> WatchBoard(string repositoryId, string boardId) => boards.WatchAsync(Context, repositoryId, boardId);

    public async Task<DashboardBoardPage> ReadChanges(long sinceRevision, long? snapshotRevision, int cursor)
    {
        var (repository, board, caller) = boards.AuthorizedScope(Context);
        var args = PageQuery(repository, board, sinceRevision, snapshotRevision, cursor);
        var reply = await application.ExecuteAsync(caller, RelayTools.TaskGet, JsonSerializer.SerializeToElement(args), Context.ConnectionAborted);
        if (reply.Code == RelayErrorCodes.DeltaRestartRequired || reply.Code == RelayErrorCodes.InvalidArguments && sinceRevision > 0)
            return new(0, null, [], Restart: true);
        if (!reply.Ok) throw new HubException("Board changes are unavailable.");
        var page = ProjectPage(reply);
        boards.AuthorizedScope(Context);
        return page;
    }

    internal static JsonObject PageQuery(string repository, string board, long sinceRevision, long? snapshotRevision, int cursor)
    {
        var args = new JsonObject
        {
            ["repositoryId"] = repository, ["boardId"] = board, ["sinceRevision"] = sinceRevision,
            ["cursor"] = cursor, ["limit"] = 24, ["dashboardRows"] = true
        };
        if (snapshotRevision.HasValue) args["snapshotRevision"] = snapshotRevision.Value;
        return args;
    }

    internal static DashboardBoardPage ProjectPage(RelayReply reply)
    {
        static string[] Names(JsonElement item, string field) =>
            item.TryGetProperty(field, out var values) && values.ValueKind == JsonValueKind.Array
                ? values.EnumerateArray().Select(v => v.GetString()!).ToArray() : [];
        using var data = JsonDocument.Parse(reply.DataJson);
        var page = data.RootElement;
        var now = DateTimeOffset.UtcNow;
        var rows = page.GetProperty("items").EnumerateArray().Select(item =>
        {
            DateTimeOffset? leaseUntil = item.TryGetProperty("leaseUntil", out var lease) && lease.ValueKind == JsonValueKind.String &&
                lease.TryGetDateTimeOffset(out var until) ? until : null;
            return new DashboardBoardRow(
                item.GetProperty("taskId").GetString()!, item.TryGetProperty("version", out var version) ? version.GetInt64() : 0,
                item.TryGetProperty("owner", out var owner) ? owner.GetString() : null,
                leaseUntil > now,
                item.TryGetProperty("pendingActions", out var pending) ? pending.GetBoolean() : null,
                Scalar(item, "state"), item.TryGetProperty("archived", out var archived) && archived.GetBoolean(), leaseUntil,
                Scalar(item, "title"), Scalar(item, "milestone"), Scalar(item, "updatedBy"),
                DateTimeOffset.TryParse(Scalar(item, "updatedAt"), out var updated) ? updated : null,
                Scalar(item, "blockerKind"), Scalar(item, "blocker"), Scalar(item, "humanAnswerRecipient") ?? Scalar(item, "target"), Scalar(item, "parentTaskId"),
                item.TryGetProperty("review", out var review) && review.ValueKind == JsonValueKind.Object
                    ? new(Scalar(review, "commit")!, review.TryGetProperty("pullRequest", out var pr) && pr.ValueKind == JsonValueKind.Number ? pr.GetInt32() : null,
                        Scalar(review, "branch")!, Scalar(review, "reviewer")!, Scalar(review, "conclusion")!) : null,
                item.TryGetProperty("humanDecisionsAnswered", out var answered) && answered.GetBoolean(),
                item.TryGetProperty("answersRecorded", out var recorded) ? recorded.GetInt32() : 0,
                item.TryGetProperty("answersQueued", out var queued) ? queued.GetInt32() : 0,
                item.TryGetProperty("answersFailed", out var failed) ? failed.GetInt32() : 0,
                DateTimeOffset.TryParse(Scalar(item, "reviewedAt"), out var reviewedAt) ? reviewedAt : null,
                DateTimeOffset.TryParse(Scalar(item, "lastResumedAt"), out var resumedAt) ? resumedAt : null,
                Scalar(item, "unfinishedAction"), DateTimeOffset.TryParse(Scalar(item, "completedAt"), out var completedAt) ? completedAt : null,
                item.TryGetProperty("providerRejected", out var rejected) && rejected.GetBoolean(),
                Scalar(item, "reportedOutcome"), Scalar(item, "completedBySessionId"),
                item.TryGetProperty("assessment", out var assessment) && assessment.ValueKind == JsonValueKind.Object
                    ? new(Scalar(assessment, "outcome")!, Scalar(assessment, "correction")!, Scalar(assessment, "reason")!,
                        Scalar(assessment, "actor")!, Scalar(assessment, "at")!) : null, Scalar(item, "taskTarget"),
                Names(item, "dependsOn"), Names(item, "unfinished"), Names(item, "resources"), Names(item, "held"),
                Names(item, "staleReasons"), GraphTruncated: item.TryGetProperty("graphTruncated", out var partial) && partial.GetBoolean(),
                PickupStanding: item.TryGetProperty("pickupStanding", out var pickup) && pickup.ValueKind == JsonValueKind.Number ? pickup.GetInt64() : null);
        }).ToArray();
        return new(page.GetProperty("snapshotRevision").GetInt64(),
            page.GetProperty("nextCursor") is { ValueKind: JsonValueKind.Number } next ? next.GetInt32() : null, rows, SampledAt: now,
            StandingRevision: page.TryGetProperty("standingRevision", out var standing) ? standing.GetInt64() : null);
    }

    private static string? Scalar(JsonElement value, string key) =>
        value.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    public async Task<DashboardReportPage> ReadReports(string taskId, long version, int cursor)
    {
        var (repository, board, caller) = boards.AuthorizedScope(Context);
        var args = JsonSerializer.SerializeToElement(new { repositoryId = repository, boardId = board, taskId, section = "dashboardEvidence", cursor, limit = 4 });
        var reply = await application.ExecuteAsync(caller, RelayTools.TaskGet, args, Context.ConnectionAborted);
        if (!reply.Ok || reply.Version != version) throw new HubException("Task changed. Reopen its reports.");
        using var json = JsonDocument.Parse(reply.DataJson);
        var page = json.RootElement;
        var reports = page.GetProperty("items").EnumerateArray().Select(entry =>
        {
            if (Scalar(entry, "handoffLabel") is { } handoffLabel)
            {
                var detail = Scalar(entry, "detail");
                if (entry.TryGetProperty("leaseUntil", out var lease) && lease.TryGetDateTimeOffset(out var until))
                {
                    var status = until <= DateTimeOffset.UtcNow ? "Lease expired" : "Lease expires";
                    detail = $"{detail}. {status} {until:O}.";
                    if (Scalar(entry, "resources") is { Length: > 0 } resources) detail += $" Resources recorded on that claim: {resources}.";
                }
                return $"{handoffLabel}\n{detail}";
            }
            if (entry.TryGetProperty("criterion", out var criterion))
            {
                var result = Scalar(criterion, "result")?.Replace('_', ' ');
                var label = $"Criterion {Scalar(criterion, "id")} · {result}\n{Scalar(criterion, "description")}";
                if (Scalar(criterion, "evidenceRef") is not { } evidence) return label;
                var kind = Scalar(criterion, "evidenceKind")?.Replace('_', ' ') ?? "kind unreported";
                var text = $"{label}\nEvidence ({kind}): {evidence}";
                if (!criterion.TryGetProperty("source", out var source) || source.ValueKind != JsonValueKind.Object) return text;
                var lines = source.TryGetProperty("startLine", out var first)
                    ? $":{first}" + (source.TryGetProperty("endLine", out var last) ? $"-{last}" : "") : "";
                var location = Scalar(source, "path") is { } path ? $" · {path}{lines}" : "";
                var status = Scalar(criterion, "sourceStatus")?.Replace('_', ' ') ?? "unavailable";
                var support = Scalar(criterion, "reportedSupport") ?? "unchecked";
                var flag = criterion.TryGetProperty("needsReview", out var check) && check.ValueKind == JsonValueKind.True ? " · Needs review" : "";
                return $"{text}\n{Scalar(source, "commit")}{location}\nGit reference {status} · File {Scalar(criterion, "freshness")} · Reported support {support}{flag}";
            }
            if (entry.TryGetProperty("goalComparison", out var goal))
            {
                var status = Scalar(goal, "status") switch { "matches" => "wording matches", "text_differs" => "wording differs", _ => "unknown" };
                return $"Goal comparison · {status}\nBoard: {Scalar(goal, "boardGoal")}\nNative client at {Scalar(goal, "observedAt")}: {Scalar(goal, "nativeGoal")}";
            }
            var by = Scalar(entry, "author");
            if (Scalar(entry, "text") is { } message) return $"{by} · {Scalar(entry, "at")}\n{message}";
            var title = $"{Scalar(entry, "actionId")} · {Scalar(entry, "outcome")} · {by} · {Scalar(entry, "at")}";
            var body = entry.TryGetProperty("report", out var report) ? report.ToString() : "";
            if (entry.TryGetProperty("review", out var review) && review.ValueKind == JsonValueKind.Object)
                title += $"\n{Scalar(review, "branch")} @ {Scalar(review, "commit")} · {Scalar(review, "conclusion")}";
            return body.Length > 0 ? title + "\n" + body : title;
        }).ToArray();
        boards.AuthorizedScope(Context);
        return new(version, reports, page.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.Number ? next.GetInt32() : null);
    }

    public async Task<JsonElement> ReadTaskJournal(string taskId, string section, string? filter, int cursor, long? version)
    {
        var (repository, board, caller) = boards.AuthorizedScope(Context);
        if (section is not ("timeline" or "checkpoint" or "replay") || string.IsNullOrWhiteSpace(taskId) || cursor < 0 ||
            filter is { Length: > 40 }) throw new HubException("Invalid task history request.");
        var args = JsonSerializer.SerializeToElement(new { repositoryId = repository, boardId = board, taskId, section,
            factKey = filter ?? "", cursor, limit = 6 });
        var reply = await application.ExecuteAsync(caller, RelayTools.TaskGet, args, Context.ConnectionAborted);
        boards.AuthorizedScope(Context);
        if (!reply.Ok || version.HasValue && version != reply.Version) throw new HubException("Task changed or unavailable.");
        using var json = JsonDocument.Parse(reply.DataJson);
        return JsonSerializer.SerializeToElement(new { version = reply.Version, data = json.RootElement });
    }

    public async Task<JsonElement> ReadWorkflowTemplate(JsonElement template, int? cursor)
    {
        var (repository, board, caller) = boards.AuthorizedScope(Context);
        if (template.ValueKind != JsonValueKind.Object || cursor < 0) throw new HubException("Invalid template query.");
        var request = new Dictionary<string, object> { ["repositoryId"] = repository, ["boardId"] = board, ["template"] = template };
        if (cursor.HasValue) request["cursor"] = cursor.Value;
        var reply = await application.ExecuteAsync(caller, RelayTools.TaskGet,
            JsonSerializer.SerializeToElement(request), Context.ConnectionAborted);
        boards.AuthorizedScope(Context);
        using var doc = JsonDocument.Parse(reply.DataJson);
        if (!reply.Ok)
        {
            var reason = doc.RootElement.TryGetProperty("field", out var field) && field.GetString() == "template"
                && doc.RootElement.TryGetProperty("reason", out var detail) ? detail.GetString() : null;
            throw new HubException(reason ?? "Template unavailable. Refresh the list and check the input size.");
        }
        // Only project template fields. Application replies can also carry unrelated hints.
        var data = doc.RootElement;
        return JsonSerializer.SerializeToElement(data.EnumerateObject()
            .Where(p => p.Name is "name" or "version" or "definition" or "requests" or "names" or "nextCursor")
            .ToDictionary(p => p.Name, p => p.Value));
    }

    public async Task<JsonElement> ReadPreflight(string taskId, int cursor)
    {
        var (repository, board, caller) = boards.AuthorizedScope(Context);
        if (string.IsNullOrWhiteSpace(taskId) || cursor < 0) throw new HubException("Invalid task.");
        var args = JsonSerializer.SerializeToElement(new { repositoryId = repository, boardId = board, taskId, section = "preflight", cursor });
        var reply = await application.ExecuteAsync(caller, RelayTools.TaskGet, args, Context.ConnectionAborted);
        boards.AuthorizedScope(Context);
        if (!reply.Ok) throw new HubException("Assignment check unavailable.");
        using var doc = JsonDocument.Parse(reply.DataJson);
        var data = doc.RootElement;
        if (!data.TryGetProperty("items", out _) || !data.TryGetProperty("taskVersion", out _))
            throw new HubException("Incomplete assignment check.");
        return JsonSerializer.SerializeToElement(data.EnumerateObject()
            .Where(p => p.Name is "taskVersion" or "checkedAt" or "advisory" or "items" or "total" or "unfinished" or "directoryTruncated" or "nextCursor")
            .ToDictionary(p => p.Name, p => p.Value));
    }

    public async Task<JsonElement> ReadTaskInsights(string section, string key, int cursor)
    {
        var (repository, board, caller) = boards.AuthorizedScope(Context);
        if (section is not ("why" or "conflicts" or "delegation") || key is null || key.Length > 300 || cursor < 0)
            throw new HubException("Invalid task lookup.");
        var request = new Dictionary<string, object> { ["repositoryId"] = repository, ["boardId"] = board,
            ["section"] = section, ["cursor"] = cursor, ["limit"] = 4 };
        if (section == "delegation") request["taskId"] = key;
        if (section == "why") request["factKey"] = key;
        var reply = await application.ExecuteAsync(caller, RelayTools.TaskGet,
            JsonSerializer.SerializeToElement(request), Context.ConnectionAborted);
        boards.AuthorizedScope(Context);
        if (!reply.Ok) throw new HubException("Task or revision unavailable.");
        using var doc = JsonDocument.Parse(reply.DataJson);
        var page = doc.RootElement;
        return JsonSerializer.SerializeToElement(new
        {
            items = page.GetProperty("items"), summary = page.GetProperty("summary"), total = page.GetProperty("total"),
            revision = page.GetProperty("boardRevision"), next = page.TryGetProperty("nextCursor", out var next) ? next : (JsonElement?)null
        });
    }

    public async Task<DashboardReviewHistoryPage> ReadReviewHistory(string taskId, int cursor, long? version)
    {
        var (repository, board, caller) = boards.AuthorizedScope(Context);
        var args = JsonSerializer.SerializeToElement(new { repositoryId = repository, boardId = board, taskId, section = "reviewHistory", cursor, limit = 4 });
        var reply = await application.ExecuteAsync(caller, RelayTools.TaskGet, args, Context.ConnectionAborted);
        if (!reply.Ok || (version.HasValue && version != reply.Version)) throw new HubException("Task unavailable or changed.");
        using var data = JsonDocument.Parse(reply.DataJson);
        var page = data.RootElement;
        var items = page.GetProperty("items").EnumerateArray().Select(entry =>
        {
            var packet = entry.TryGetProperty("packet", out var nested) ? nested : entry;
            return new DashboardReviewEntry(Scalar(packet, "id")!, Scalar(packet, "baseCommit"), Scalar(packet, "commit")!, Scalar(packet, "source")!,
                Scalar(packet, "reviewer"), Scalar(packet, "recordedAt"), Scalar(packet, "conclusion"), Scalar(entry, "findingId"),
                Scalar(entry, "description"), Scalar(entry, "presence"), Scalar(entry, "evidence"), Scalar(entry, "reporter"), Scalar(entry, "recordedAt"));
        }).ToArray();
        boards.AuthorizedScope(Context);
        return new(reply.Version, items, page.TryGetProperty("nextCursor", out var next) && next.ValueKind == JsonValueKind.Number ? next.GetInt32() : null);
    }

    public async Task<DashboardPinnedDiff> ReadPinnedDiff(string taskId, string packetId, long version,
        [Microsoft.AspNetCore.Mvc.FromServices] DocRepositoryRegistry registry, [Microsoft.AspNetCore.Mvc.FromServices] GitCli git)
    {
        var (repository, board, caller) = boards.AuthorizedScope(Context);
        var token = Context.ConnectionAborted;
        var args = JsonSerializer.SerializeToElement(new { repositoryId = repository, boardId = board, taskId, section = "reviewPacket", factKey = packetId });
        var reply = await application.ExecuteAsync(caller, RelayTools.TaskGet, args, token);
        if (!reply.Ok || reply.Version != version) return new("The review changed or is unavailable. Reopen the task.", null);
        using var data = JsonDocument.Parse(reply.DataJson);
        var root = data.RootElement;
        var result = registry.Find(repository) is { } repo
            ? await DashboardReviewComparison.DiffAsync(repo, git, Scalar(root, "baseCommit"), Scalar(root, "commit"), token)
            : new DashboardPinnedDiff("This repository has no registered local clone.", null);
        boards.AuthorizedScope(Context);
        return result;
    }

    public async Task<DashboardRevisionComparison> CompareReview(string commit, string branch, int? pullRequest,
        [Microsoft.AspNetCore.Mvc.FromServices] DocRepositoryRegistry registry, [Microsoft.AspNetCore.Mvc.FromServices] GitCli git)
    {
        var (repository, _, _) = boards.AuthorizedScope(Context);
        if (registry.Find(repository) is not { } repo || !DocGit.IsCommit(commit) || !DocGlob.SafeRef(branch))
            return new(null, null);
        var comparison = await DashboardReviewComparison.ReadAsync(repo, git, commit, branch, pullRequest, Context.ConnectionAborted);
        boards.AuthorizedScope(Context);
        return comparison;
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        boards.Disconnected(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }
}

internal sealed class DashboardBoardNotifier(
    IHubContext<DashboardBoardHub> hub, DashboardSecurity security, RepositoryCatalog repositories)
{
    private sealed record Viewer(HubCallerContext Context, string Repository, string Board, string Group);
    private readonly ConcurrentDictionary<string, Viewer> viewers = new(StringComparer.Ordinal);
    private readonly object admission = new();
    private readonly string instance = Guid.NewGuid().ToString("N");

    internal async Task<string> WatchAsync(HubCallerContext context, string repositoryId, string boardId)
    {
        if (!ValidId(repositoryId) || !ValidId(boardId) || repositories.Find(repositoryId) is not { } repository
            || security.Caller(context.User, DateTimeOffset.UtcNow)?.MayAccess(repository) != true)
            throw new HubException("Board access is unavailable.");
        var viewer = new Viewer(context, repository, boardId, AggregateKinds.BoardKey(repository, boardId));
        lock (admission)
        {
            if (viewers.Count >= 64 || !viewers.TryAdd(context.ConnectionId, viewer))
                throw new HubException("A board subscription is unavailable.");
        }
        try
        {
            await hub.Groups.AddToGroupAsync(context.ConnectionId, viewer.Group, context.ConnectionAborted);
            return instance;
        }
        catch
        {
            Disconnected(context.ConnectionId);
            throw;
        }
    }

    internal (string Repository, string Board, RelayCaller Caller) AuthorizedScope(HubCallerContext context)
    {
        if (viewers.TryGetValue(context.ConnectionId, out var viewer)
            && CurrentCaller(viewer) is { } caller)
            return (viewer.Repository, viewer.Board, caller);
        context.Abort();
        throw new HubException("Board access has expired.");
    }

    internal void Disconnected(string id) => viewers.TryRemove(id, out _);

    public async Task BoardChangedAsync(string repositoryId, string boardId, long revision, CancellationToken cancellationToken)
    {
        var group = AggregateKinds.BoardKey(repositoryId, boardId);
        List<string> excluded = [];
        var hasViewer = false;
        foreach (var viewer in viewers.Values)
        {
            if (viewer.Group != group) continue;
            if (CurrentCaller(viewer) is not null) hasViewer = true;
            else
            {
                excluded.Add(viewer.Context.ConnectionId);
                viewer.Context.Abort();
            }
        }
        if (hasViewer) await hub.Clients.GroupExcept(group, excluded).SendAsync("BoardChanged", revision, cancellationToken);
    }

    private RelayCaller? CurrentCaller(Viewer viewer)
    {
        var caller = security.Caller(viewer.Context.User, DateTimeOffset.UtcNow);
        return caller?.MayAccess(viewer.Repository) == true && repositories.Find(viewer.Repository) is not null ? caller : null;
    }

    private static bool ValidId(string? id) => !string.IsNullOrWhiteSpace(id)
        && id.Length <= RelayLimits.MaxIdentifierLength && !id.Any(char.IsControl);
}
