using System.Text.Json.Nodes;
using CoCern.Contracts;
using CoCern.Domain;
using CoCern.Domain.Messages;
using static CoCern.Contracts.RelayErrorCodes;
using static CoCern.Domain.JsonFields;
using static CoCern.Domain.Replies;

namespace CoCern.Core;

/// <summary>
/// Reaching other chats and answering the hub: <c>send_message</c>, the directory of chats and PCs (<c>chat_directory</c>, and
/// <c>control_request</c>'s <c>revoke_machine</c>), and <c>attention_respond</c>, a chat's answer to an attention offer.
/// </summary>
internal sealed class MessageTools(Aggregates aggregates, IMachineDirectory directory, AttentionOptions attention, CallTelemetry? telemetry, string? hubIncarnation = null, IRelayObservationSource? observations = null)
{
    /// <summary>
    /// The directory first answers whether the caller may reach the repository, as a small read, and whether the session the guard just verified holds
    /// the manager's seat. Only then is the message marked, with the generation, from the hub's state and never from the call's arguments. A former
    /// manager's message simply goes unmarked. Delivery itself enforces repository identity, and unknown recipients stay visibly pending.
    /// </summary>
    public async Task<RelayReply> SendMessageAsync(RelayCaller caller, JsonObject args)
    {
        var standing = await aggregates.Request(AggregateKinds.ControlKey, caller, new ManagerStandingQuery(Text(args, "repositoryId"), Text(args, "sessionId")));
        if (!standing.Ok) return standing;
        var seat = Aggregates.Parse(standing);
        if (IsTrue(seat, "manager")) args[ServerArguments.ManagerOrigin] = Number(seat, "generation");
        if (Text(args, "taskId").Length > 0) return await aggregates.Board(caller, RelayTools.SendMessage, args);
        var sent = await aggregates.Session(caller, RelayTools.SendMessage, args);
        return sent.Ok && Text(args, "recipientSessionId") is { Length: > 0 } recipient ? await WithRouteAsync(sent, Text(args, "repositoryId"), recipient) : sent;
    }

    /// <summary>What a receipt says when the recipient cannot be woken now.</summary>
    internal const string NoRouteNote = "The recipient is busy or offline and cannot be woken now: the message is stored and read at its next turn or inbox check. Keep working and do not wait or poll for a reply.";

    /// <summary>
    /// Whether the recipient can be woken now, said with the message's receipt as <c>recipientReachable</c>. A sender reads <c>delivery: pending</c>
    /// as "on its way" and waits for the answer; when the recipient has no live wake route the message is read at its next turn, which may be
    /// hours away, so the receipt says so and says not to wait (FC polled the Manager for a round trip all afternoon on 2026-11-06). The
    /// directory is read after the message is stored, so a slow or unavailable directory changes nothing about delivery and reads as unknown.
    /// </summary>
    private async Task<RelayReply> WithRouteAsync(RelayReply sent, string repository, string recipient)
    {
        bool? reachable = null;
        using var lookup = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            var listed = await directory.DirectoryAsync([repository], lookup.Token, hubIncarnation).WaitAsync(lookup.Token);
            if (listed.Ok && Aggregates.Parse(listed) is { } routes && routes["items"] is JsonArray items)
            {
                var row = items.OfType<JsonObject>().FirstOrDefault(item => Text(item, "relaySessionId") == recipient);
                reachable = row is not null && IsTrue(row, "reachable") ? true : IsTrue(routes, "truncated") ? null : false;
            }
        }
        // This lookup is advisory and follows the committed send; cancellation or failure cannot discard its receipt.
        catch (Exception) { return sent; }
        if (reachable is null) return sent;
        var data = Aggregates.Parse(sent);
        data["recipientReachable"] = reachable;
        if (reachable == false) data["note"] = NoRouteNote;
        return Ok(data, sent.Version);
    }

    /// <summary>The chats on every PC, for the call's repository.</summary>
    public async Task<RelayReply> DirectoryAsync(JsonObject args, CancellationToken cancellationToken = default)
    {
        var repository = Text(args, "repositoryId");
        var listed = await directory.DirectoryAsync([repository], cancellationToken, hubIncarnation);
        var target = Text(args, "targetSessionId");
        if (!listed.Ok || target.Length == 0) return listed;
        var directoryData = Aggregates.Parse(listed);
        var entry = (directoryData["items"] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(item => Text(item, "relaySessionId") == target && Text(item, "repositoryId") == repository);
        if (entry is null) return Error(NotFound, new { directoryTruncated = IsTrue(directoryData, "truncated") });
        var now = DateTimeOffset.UtcNow;
        var evidence = observations is null ? null : await observations.ReadObservationAsync(now, hubIncarnation ?? "", cancellationToken);
        var chat = evidence?.Sessions.FirstOrDefault(s => s.RepositoryId == repository && s.SessionId == target);
        static object History(DateTimeOffset? at) => new { status = at.HasValue ? "observed" : "unknown", source = at.HasValue ? "successful foreground MCP call" : null, observedAt = at };
        return Ok(new
        {
            chat = entry, checkedAt = now,
            capabilities = new
            {
                directWake = new { status = IsTrue(entry, "reachable") ? "reachable" : "unconfirmed",
                    source = chat?.RouteEvidenceSource, observedAt = chat?.RouteObservedAt, freshUntil = chat?.RouteFreshUntil },
                readInbox = History(chat?.LastInboxReadAt), recordDecision = History(chat?.LastDecisionCallAt), eventWait = History(chat?.LastEventWaitAt)
            }
        });
    }

    /// <summary>Revoking a machine is a discovery concern, not a control-aggregate one: it needs the machine ID and is refused for non-administrators by the discovery grain.</summary>
    public Task<RelayReply> RevokeMachineAsync(RelayCaller caller, JsonObject args) =>
        Text(args, "machineId").Length == 0 ? Task.FromResult(Error(InvalidArguments)) : directory.RevokeAsync(caller, Text(args, "machineId"), CancellationToken.None);

    /// <summary>The agent's answer to an attention item. "Later" uses the hub's configured snooze; a client cannot set it.</summary>
    public async Task<RelayReply> RespondToAttentionAsync(RelayCaller caller, JsonObject args)
    {
        args["snoozeBoundaries"] = attention.SnoozeBoundaries;
        var reply = await aggregates.Session(caller, RelayTools.AttentionRespond, args);
        if (!reply.Ok) return reply;
        var data = Aggregates.Parse(reply);
        // Each answered item counts once, as it would have answered alone. One that was not answered has no outcome.
        IEnumerable<JsonObject> answered = data["results"] is JsonArray results ? results.OfType<JsonObject>().Where(row => Text(row, "outcome").Length > 0) : [data];
        foreach (var one in answered) telemetry?.RecordOutcome(args, Text(one, "kind"), Text(one, "outcome"), Text(one, "itemId"));
        return reply;
    }
}
