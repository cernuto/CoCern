using System.Globalization;
using System.Text.Json.Nodes;
using CoCern.Contracts;
using CoCern.Domain.State;
using static CoCern.Contracts.RelayErrorCodes;
using static CoCern.Domain.JsonFields;
using static CoCern.Domain.Replies;

namespace CoCern.Domain;

internal static class TaskHandoff
{
    internal static RelayReply Update(AggregateContext context, BoardTask task)
    {
        var args = context.Args;
        if (context.Operation != RelayTools.TaskUpdate || args["handoff"] is not JsonObject input
            || args.ContainsKey("workflow") || args.ContainsKey("actionReports") || args.ContainsKey("usage") || TaskActions.CarriesMilestone(args))
            return Error(InvalidArguments, new { field = "handoff", reason = "Use a standalone task update." }, task.Version);
        if (input["checkout"] is not JsonObject checkout || !ValidCheckout(checkout, context.Now))
            return Error(InvalidArguments, new { field = "handoff.checkout" }, task.Version);

        JsonObject handoff;
        if (input.ContainsKey("confirmRevision"))
        {
            if (input.Any(x => x.Key is not ("confirmRevision" or "checkout"))
                || input["confirmRevision"] is not JsonValue version || !version.TryGetValue<long>(out var revision) || revision <= 0)
                return Error(InvalidArguments, new { field = "handoff.confirmRevision" }, task.Version);
            if (task.Json["handoff"] is not JsonObject published || Number(published, "revision") != revision)
                return Error(RelayErrorCodes.VersionConflict, new { field = "handoff.confirmRevision", current = task.Json["handoff"]?["revision"] }, task.Version);
            var recipient = Text(published, "recipientSessionId");
            var ownsCheckpoint = recipient.Length == 0 && task.Owner == context.SessionId && task.LeaseUntil > context.Now
                && Text(published, "sourceSessionId") != context.SessionId;
            if (recipient != context.SessionId && !ownsCheckpoint) return Error(SessionDenied);
            if (ObservedAt(checkout) < published["publishedAt"]!.GetValue<DateTimeOffset>().AddMinutes(-5))
                return Error(InvalidArguments, new { field = "handoff.checkout.observedAt", reason = "Confirm from a current observation of the recipient checkout." }, task.Version);
            if (published["receipt"]?["checkout"] is JsonObject previous
                && ObservedAt(checkout) < ObservedAt(previous))
                return Error(InvalidArguments, new { field = "handoff.checkout.observedAt", reason = "An older observation cannot replace a newer receipt." }, task.Version);
            handoff = published;
            if (ownsCheckpoint) handoff["recipientSessionId"] = context.SessionId;
            handoff["receipt"] = new JsonObject
            {
                ["sessionId"] = context.SessionId, ["confirmedAt"] = context.Now, ["revision"] = revision,
                ["checkout"] = checkout.DeepClone(), ["commitMatches"] = StringComparer.OrdinalIgnoreCase.Equals(Text(checkout, "commit"), Text(published["checkout"]!.AsObject(), "commit"))
            };
        }
        else
        {
            if (task.Owner != context.SessionId || task.LeaseUntil <= context.Now) return Error(ClaimRequired);
            if (input.Any(x => x.Key is not ("recipientSessionId" or "nextStep" or "checkout" or "contextRef"))
                || !ValidText(input, "recipientSessionId", RelayLimits.MaxIdentifierLength, optional: true)
                || Text(input, "recipientSessionId") == context.SessionId || !ValidText(input, "nextStep", 512)
                || input.ContainsKey("contextRef") && (!SessionContextResourceUri.TryParse(Text(input, "contextRef"), out var reference)
                    || reference.EntryId is null || !StringComparer.OrdinalIgnoreCase.Equals(reference.RepositoryId, context.Repository)))
                return Error(InvalidArguments, new { field = "handoff" }, task.Version);
            handoff = input.DeepClone().AsObject();
            handoff["revision"] = task.Version + 1;
            handoff["publishedAt"] = context.Now;
            handoff["sourceSessionId"] = context.SessionId;
            task.Json["handoff"] = handoff;
        }
        task.UpdatedAt = context.Now;
        task.UpdatedBy = context.Caller.PrincipalId;
        task.Version++;
        return Ok(new { taskId = task.TaskId, version = task.Version, handoffRevision = Number(handoff, "revision"),
            confirmed = handoff["receipt"] != null, commitMatches = handoff["receipt"]?["commitMatches"] }, task.Version);
    }

    private static bool ValidText(JsonObject input, string key, int maximum, bool optional = false) =>
        optional && !input.ContainsKey(key) || input[key] is JsonValue value && value.TryGetValue<string>(out var s)
        && !string.IsNullOrWhiteSpace(s) && s.Length <= maximum && !s.Any(char.IsControl);

    private static DateTimeOffset? ObservedAt(JsonObject checkout) =>
        DateTimeOffset.TryParseExact(Text(checkout, "observedAt"), ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ssK"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp) ? timestamp : null;

    private static bool ValidCheckout(JsonObject checkout, DateTimeOffset now)
    {
        var sha = Text(checkout, "commit");
        return !checkout.Any(x => x.Key is not ("machine" or "location" or "branch" or "commit" or "observedAt" or "dirty" or "sharedRef" or "aheadOfSharedRef" or "localOnly"))
            && ValidText(checkout, "machine", 128) && ValidText(checkout, "location", 384)
            && sha.Length is 40 or 64 && sha.All(char.IsAsciiHexDigit)
            && ObservedAt(checkout) is { } at && at <= now.AddMinutes(5)
            && ValidText(checkout, "branch", 128, true) && ValidText(checkout, "sharedRef", 128, true)
            && ValidText(checkout, "localOnly", 384, true)
            && (!checkout.ContainsKey("dirty") || checkout["dirty"] is JsonValue dirty && dirty.TryGetValue<bool>(out _))
            && (!checkout.ContainsKey("aheadOfSharedRef") || checkout.ContainsKey("sharedRef")
                && checkout["aheadOfSharedRef"] is JsonValue ahead && ahead.TryGetValue<int>(out var count) && count >= 0);
    }

    internal static RelayReply Read(BoardTask task)
    {
        if (task.Json["handoff"] is not JsonObject handoff) return Error(NotFound);
        return Ok(new
        {
            handoff, taskId = task.TaskId, owner = task.Owner, leaseUntil = task.Json[BoardTask.LeaseUntilKey],
            resourceIds = task.ClaimedResources, unfinishedActions = task.ActionRecords.Where(TaskActions.IsUnresolved)
                .Select(action => new { actionId = action.ActionId, attempt = action.Attempt, status = action.Status, restoration = action.Restoration })
        }, task.Version);
    }

    internal static IEnumerable<JsonNode> Evidence(BoardTask task)
    {
        if (task.Json["handoff"] is not JsonObject handoff)
        {
            if (task.ActionRecords.Any(TaskActions.IsStranded))
                yield return Report("Recovery", "No checkout observation was published before the worker closed.");
            yield break;
        }
        var revision = Number(handoff, "revision");
        var recipient = Text(handoff, "recipientSessionId");
        var routing = recipient.Length == 0 ? "No recipient selected." : $"Named recipient: {recipient}.";
        var contextRef = Text(handoff, "contextRef");
        var next = $"Handoff revision {revision}. {routing}\nNext action: {Text(handoff, "nextStep")}";
        if (contextRef.Length > 0) next += $"\nSaved context: {contextRef}";
        yield return Report("Handoff", next);
        yield return Report("Source checkout", Describe(handoff["checkout"]!.AsObject()));
        if (handoff["receipt"] is JsonObject receipt)
        {
            var match = receipt["commitMatches"]!.GetValue<bool>() ? "matches" : "differs from";
            yield return Report("Recipient checkout", $"{Text(receipt, "sessionId")} confirmed revision {revision} at {receipt["confirmedAt"]}. Recipient commit {match} source.\n{Describe(receipt["checkout"]!.AsObject())}");
        }
        else if (recipient.Length > 0) yield return Report("Receipt", "Awaiting recipient confirmation.");
        var claim = Report("Task claim", task.Owner.Length == 0 ? "Released" : task.Owner);
        if (task.Owner.Length > 0)
        {
            claim["leaseUntil"] = task.LeaseUntil;
            claim["resources"] = string.Join(", ", task.ClaimedResources);
        }
        yield return claim;
        foreach (var action in task.ActionRecords.Where(TaskActions.IsUnresolved))
            yield return Report("Unfinished action", $"{action.ActionId}, attempt {action.Attempt}, {action.Status}. Restoration: {action.Restoration}.");
    }

    private static JsonObject Report(string heading, string body) => new() { ["handoffLabel"] = heading, ["detail"] = body };

    private static string Describe(JsonObject observation)
    {
        var branch = Text(observation, "branch", "branch unknown or detached");
        var dirty = observation["dirty"]?.GetValue<bool>() switch { true => "uncommitted changes present", false => "working tree clean", _ => "working tree status unknown" };
        var shared = observation["aheadOfSharedRef"] is { } count ? $"{count} commits ahead of {Text(observation, "sharedRef")}" : "upstream comparison unknown";
        var local = Text(observation, "localOnly", "none reported");
        return $"{Text(observation, "machine")} · {Text(observation, "location")} · {branch} @ {Text(observation, "commit")}\nObserved {Text(observation, "observedAt")}. {dirty}, {shared}. Local-only work: {local}.";
    }
}
