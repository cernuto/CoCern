using System.Text.Json.Nodes;
using CoCern.Contracts;
using CoCern.Contracts.Dashboard;
using CoCern.Core;
using CoCern.Domain;
using CoCern.Host.Dashboard;
using Orleans;
using static CoCern.Contracts.RelayErrorCodes;
using static CoCern.Domain.Replies;

namespace CoCern.Host;

/// <summary>Operator tools read exactly one canonical board, except for the authorized repository directory.</summary>
internal static class OperatorBoard
{
    internal static async Task<RelayReply> RunAsync(IServiceProvider services, RelayCaller caller, string tool, JsonObject args,
        CancellationToken cancellationToken)
    {
        if (!caller.IsAdministrator) return Error(AdministratorRequired);
        var repositoryId = args["repositoryId"]!.GetValue<string>();
        var boardId = args["boardId"]?.GetValue<string>() ?? AggregateKinds.DefaultBoard;
        if (!caller.MayAccess(repositoryId)) return Error(RepositoryDenied);
        var limit = args["limit"]?.GetValue<int>() ?? 5;
        var counter = services.GetService<ITokenCounter>();
        if (tool == RelayTools.RepositoryList)
        {
            var docs = services.GetRequiredService<DocRepositoryRegistry>().Ids;
            var ids = RepositoryCatalog.ConfiguredNames(services.GetRequiredService<IConfiguration>()).Concat(docs)
                .Where(caller.MayAccess).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            return Ok(AdminToolsService.Fitted(tool, Math.Min(ids.Length, RelayLimits.MaxPageSize),
                kept => new { repositories = ids[..kept], total = ids.Length, truncated = kept < ids.Length }, counter, least: 0));
        }

        if (tool == RelayTools.DecisionList || tool == RelayTools.DecisionAnswer && args["apply"]?.GetValue<bool>() != true)
        {
            var pending = await WaitingAsync(services, repositoryId, boardId, args["taskId"]?.GetValue<string>(),
                args["blockerId"]?.GetValue<string>(), cancellationToken);
            if (pending is null) return Error(Unavailable);
            return tool == RelayTools.DecisionList
                ? Decisions(repositoryId, boardId, pending, args["blockerId"]?.GetValue<string>(), limit, counter)
                : Preview(caller, repositoryId, boardId, args, pending);
        }

        var grains = services.GetRequiredService<IGrainFactory>();
        if (tool == RelayTools.DecisionAnswer) return await ApplyAsync(grains, caller, repositoryId, boardId, args);

        var board = grains.GetGrain<ITaskBoardGrain>(AggregateKinds.BoardKey(repositoryId, boardId));
        if (tool == RelayTools.StandingReview)
        {
            var query = new JsonObject { ["repositoryId"] = repositoryId, ["boardId"] = boardId, ["section"] = "standing" };
            return await board.ExecuteAsync(caller, RelayTools.TaskGet, query.ToJsonString());
        }

        // Use the dashboard's projection under one pinned revision. Stop on a concurrent change rather than reporting a mixed board.
        var tasks = new List<DashboardBoardRow>();
        long? revision = null;
        var cursor = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var query = DashboardBoardHub.PageQuery(repositoryId, boardId, 0, revision, cursor);
            var reply = await board.ExecuteAsync(caller, RelayTools.TaskGet, query.ToJsonString());
            if (!reply.Ok) return reply;
            var page = DashboardBoardHub.ProjectPage(reply);
            revision = page.Revision;
            tasks.AddRange(page.Items);
            if (page.NextCursor is not int next) break;
            if (next <= cursor || next >= RelayLimits.MaxRecords) return Error(DeltaRestartRequired);
            cursor = next;
        }

        if (tool == RelayTools.TaskDuplicates)
        {
            var matches = DashboardTaskMatch.Duplicates(tasks, args["title"]!.GetValue<string>()).ToArray();
            return Ok(AdminToolsService.Fitted(tool, Math.Min(limit, matches.Length), kept => new
            {
                repositoryId, boardId, revision, total = matches.Length, truncated = kept < matches.Length,
                matches = matches.Take(kept).Select(Match)
            }, counter, least: 0));
        }
        if (tool == RelayTools.ManagerBrief)
        {
            var pending = await WaitingAsync(services, repositoryId, boardId, null, null, cancellationToken);
            var recent = tasks.OrderByDescending(t => t.UpdatedAt).ThenBy(t => t.TaskId, StringComparer.Ordinal).ToArray();
            var blocked = recent.Where(t => t.WorkflowState == "blocked").ToArray();
            return Ok(AdminToolsService.Fitted(tool, Math.Min(limit, recent.Length), kept => new
            {
                repositoryId, boardId, revision, total = tasks.Count, blocked = blocked.Length,
                completed = tasks.Count(t => t.WorkflowState == "completed"),
                pendingActions = tasks.Count(t => t.UnresolvedActions == true),
                pendingDecisions = pending?.Count, decisionsIncomplete = pending?.Truncated != false,
                blockers = blocked.Take(kept).Select(t => new { t.TaskId, t.BlockerKind, t.Blocker, t.Owner }),
                recent = recent.Take(kept).Select(t => new
                {
                    t.TaskId, t.Title, t.WorkflowState, t.Owner, t.UpdatedAt, t.ReviewedAt, t.LastResumedAt, t.CompletedAt, t.UnfinishedAction
                }),
                truncated = kept < recent.Length
            }, counter, least: 0));
        }
        if (tool != RelayTools.AssignmentSuggest) return Error(UnknownTool);
        var taskId = args["taskId"]!.GetValue<string>();
        if (tasks.FirstOrDefault(t => t.TaskId == taskId) is not { } row) return Error(NotFound);
        if (row.WorkflowState == "completed") return Error(InvalidArguments, new { field = "taskId", required = "open task" });
        var source = services.GetRequiredService<IRelayObservationSource>();
        var now = DateTimeOffset.UtcNow;
        var observation = await source.ReadObservationAsync(now, services.GetRequiredService<RelayApplication>().IncarnationId, cancellationToken);
        if (observation is null) return Error(Unavailable);
        var ranked = DashboardTaskMatch.RankCandidates(tasks, row, observation.Sessions, repositoryId, now);
        return Ok(AdminToolsService.Fitted(tool, Math.Min(limit, ranked.Length), kept => new
        {
            repositoryId, boardId, revision, taskId, total = ranked.Length, truncated = observation.SessionsTruncated || kept < ranked.Length,
            candidates = ranked.Take(kept).Select(c => new
            {
                c.Chat.SessionId, c.Chat.Label, c.Chat.Provider, c.Chat.UnreadMessages, c.Busy, activeClaims = c.Active,
                completions = c.Total, relatedCompletions = c.Related, assessed = c.Assessed, acceptedUnchanged = c.Accepted,
                closest = c.Best is { } match ? Match(match) : null
            })
        }, counter, least: 0));
    }

    private static object Match(DashboardTaskMatch match) => new
    {
        match.Task.TaskId, match.Task.Title, match.Task.WorkflowState, match.Task.UpdatedAt, match.Score, match.Reason
    };

    private static async Task<DashboardWaiting?> WaitingAsync(IServiceProvider services, string repositoryId, string boardId,
        string? taskId, string? blockerId, CancellationToken cancellationToken)
    {
        var source = services.GetRequiredService<IRelayObservationSource>();
        var rows = await source.ReadWaitingAsync(repositoryId, cancellationToken);
        if (rows is null) return null;
        // Filter before the dashboard cap so a busy sibling board cannot crowd this board out.
        return WaitingList.Build(rows with
        {
            Boards = rows.Boards.Where(b => b.BoardId == boardId && taskId is null && blockerId is null).ToArray(),
            Blockers = rows.Blockers.Where(b => b.BoardId == boardId && (taskId is null || b.TaskId == taskId) &&
                (blockerId is null || b.Decisions.Any(d => d.BlockerId == blockerId && d.Answer is null))).ToArray(),
            Mail = [], Reports = []
        }, DateTimeOffset.UtcNow, repositoryId);
    }

    private static RelayReply Decisions(string repositoryId, string boardId, DashboardWaiting pending, string? blockerId, int limit, ITokenCounter? counter)
    {
        var items = pending.Items.OrderByDescending(item => item.LastPrerequisiteCount)
            .ThenByDescending(item => item.DependentCount).ThenBy(item => item.Since)
            .SelectMany(item => Questions(item, blockerId)).ToArray();
        return Ok(AdminToolsService.Fitted(RelayTools.DecisionList, Math.Min(limit, items.Length), kept => new
        {
            repositoryId, boardId, observed = items.Length, items = items[..kept], truncated = pending.Truncated || kept < items.Length
        }, counter, least: 0));
    }

    private static IEnumerable<object> Questions(DashboardWaitingItem item, string? blockerId)
    {
        if (item.Decisions.Length == 0)
        {
            yield return new { item.Kind, item.TaskId, item.ProposalId, item.Text, item.Since };
            yield break;
        }
        foreach (var decision in item.Decisions.Where(d => d.Answer is null && (blockerId is null || d.BlockerId == blockerId)))
            yield return new
            {
                item.Kind, item.TaskId, expectedVersion = item.TaskVersion, ownerSessionId = item.SessionId, decision.BlockerId,
                decision.Question, decision.Options, decision.RecommendedOption, decision.RecheckCondition, item.Since, item.ExpiresAt,
                item.DependentCount, item.LastPrerequisiteCount
            };
    }

    private static string PreviewId(RelayCaller caller, string repositoryId, string boardId, JsonObject args) =>
        OperatorPreview.Id(caller, RelayTools.DecisionAnswer, new
        {
            repositoryId, boardId, taskId = args["taskId"]!.GetValue<string>(), expectedVersion = args["expectedVersion"]!.GetValue<long>(),
            blockerId = args["blockerId"]!.GetValue<string>(), ownerSessionId = args["ownerSessionId"]!.GetValue<string>(),
            option = args["option"]!.GetValue<string>()
        });

    private static RelayReply Preview(RelayCaller caller, string repositoryId, string boardId, JsonObject args, DashboardWaiting pending)
    {
        var item = pending.Items.FirstOrDefault(i => i.TaskId == args["taskId"]!.GetValue<string>());
        var decision = item?.Decisions.FirstOrDefault(d => d.BlockerId == args["blockerId"]!.GetValue<string>());
        var option = args["option"]!.GetValue<string>();
        if (item is null || decision is null || decision.Answer is not null ||
            item.SessionId != args["ownerSessionId"]!.GetValue<string>() || item.TaskVersion != args["expectedVersion"]!.GetValue<long>() ||
            !decision.Options.Contains(option, StringComparer.Ordinal)) return Error(RelayErrorCodes.VersionConflict);
        return Ok(new
        {
            previewId = PreviewId(caller, repositoryId, boardId, args), repositoryId, boardId, taskId = item.TaskId,
            ownerSessionId = item.SessionId, expectedVersion = item.TaskVersion, blockerId = decision.BlockerId,
            question = decision.Question, option, dependentCount = item.DependentCount, lastPrerequisiteCount = item.LastPrerequisiteCount,
            effect = "Records this answer and queues it for the open owner. Dependents still wait for completion."
        });
    }

    private static async Task<RelayReply> ApplyAsync(IGrainFactory grains, RelayCaller caller, string repositoryId, string boardId, JsonObject args)
    {
        var words = args["humanWords"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(words) || words.Length > RelayLimits.MaxDecisionHumanWordsLength) return Error(InvalidArguments);
        var previewId = args["previewId"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(previewId)) return Error(InvalidArguments);
        // Forward only the approved fields. The board fingerprints the quotation and preview with the rest of the selection.
        var command = new JsonObject
        {
            ["repositoryId"] = repositoryId, ["boardId"] = boardId, ["taskId"] = args["taskId"]!.GetValue<string>(),
            ["expectedVersion"] = args["expectedVersion"]!.GetValue<long>(), ["blockerId"] = args["blockerId"]!.GetValue<string>(),
            ["option"] = args["option"]!.GetValue<string>(), ["requestId"] = args["requestId"]!.GetValue<string>(),
            ["expectedOwner"] = args["ownerSessionId"]!.GetValue<string>(), ["previewId"] = previewId, ["humanWords"] = words
        };
        var actor = new RelayCaller(caller.PrincipalId, true, [repositoryId], IsInternal: true);
        if (previewId != PreviewId(caller, repositoryId, boardId, args))
        {
            // After a hub restart, permit only an exact receipt replay. The board consults the receipt before this transient refusal.
            command[Operations.HumanDecisionOwnerRefusalField] = InvalidArguments;
            return await grains.GetGrain<ITaskBoardGrain>(AggregateKinds.BoardKey(repositoryId, boardId))
                .ExecuteAsync(actor, Operations.AnswerHumanBlocker, command.ToJsonString());
        }
        return await DashboardManagerManagement.SubmitToOwnerAsync(grains, actor, Operations.AnswerHumanBlocker, command);
    }
}
