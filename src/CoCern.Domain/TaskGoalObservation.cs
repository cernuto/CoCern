using System.Globalization;
using System.Text.Json.Nodes;
using CoCern.Contracts;
using CoCern.Domain.State;
using static CoCern.Domain.Replies;

namespace CoCern.Domain;

internal static class TaskGoalObservation
{
    internal const string Key = "nativeGoal";

    internal static RelayReply Read(AggregateContext context, BoardTask task)
    {
        if (Decode(context.Args, context.Now, out var snapshot) is { } invalid) return invalid;
        var fromRequest = snapshot is not null;
        if (!fromRequest && task.Owner == context.SessionId && task.LeaseUntil > context.Now) snapshot = Current(task);
        var comparison = Compare(task, snapshot);
        comparison["checkedAt"] = context.Now.ToString("O");
        comparison["observation"] = fromRequest ? "supplied" : snapshot is null ? "unknown" : "previously_reported";
        return Ok(comparison, task.Version);
    }

    // The native client reports what it actually read. A board objective is never a substitute for that observation.
    internal static RelayReply? Decode(JsonObject args, DateTimeOffset now, out JsonObject? snapshot)
    {
        snapshot = null;
        if (!args.ContainsKey(Key)) return null;
        if (args[Key] is not JsonObject input || input["objective"] is not JsonValue objectiveValue
            || !objectiveValue.TryGetValue<string>(out var objective) || string.IsNullOrWhiteSpace(objective) || objective.Length > 2048
            || input["observedAt"] is not JsonValue timeValue || !timeValue.TryGetValue<string>(out var time)
            || !DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.None, out var observed)
            || !(time.EndsWith('Z') || time.Length > 6 && (time[^6] is '+' or '-') && time[^3] == ':')
            || observed > now || observed == DateTimeOffset.MinValue)
            return Error(RelayErrorCodes.InvalidArguments, new { field = Key, expected = "objective (1–2048 characters) and observedAt (ISO timestamp with offset)" });
        snapshot = new JsonObject { ["objective"] = objective, ["observedAt"] = observed.ToUniversalTime().ToString("O") };
        return null;
    }

    internal static JsonObject Compare(BoardTask task, JsonObject? snapshot)
    {
        var board = task.Workflow?.Packet?.Goal;
        var observed = snapshot?["objective"]?.GetValue<string>();
        var status = board is null || observed is null ? "unknown" :
            string.Equals(board.Trim(), observed.Trim(), StringComparison.Ordinal) ? "matches" : "text_differs";
        return new JsonObject
        {
            ["taskId"] = task.TaskId, ["version"] = task.Version, ["boardGoal"] = board, ["status"] = status,
            ["nativeGoal"] = observed, ["observedAt"] = snapshot?["observedAt"]?.DeepClone(),
            ["source"] = observed is null ? null : "client-reported native goal"
        };
    }

    internal static JsonObject? Current(BoardTask task) =>
        task.Json[Key] is JsonObject saved && task.Owner.Length > 0 && JsonFields.Text(saved, "sessionId") == task.Owner
        && saved["claimGeneration"]?.GetValue<long>() == task.ClaimGeneration ? saved : null;
}
