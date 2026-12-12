using System.Text.Json.Nodes;

namespace CoCern.Contracts;

/// <summary>The same field definitions drive discovery and admission, including when an adapter forwards tool_call.</summary>
public static class OperatorTools
{
    private sealed record Field(string Name, string Type, long Min = 0, long Max = 0)
    {
        public object Schema => Type switch
        {
            "integer" => new { type = Type, minimum = Min, maximum = Max },
            "string" => new { type = Type, minLength = 1, maxLength = Max },
            _ => new { type = Type }
        };

        public bool Accepts(JsonValue value) => Type switch
        {
            "integer" => value.TryGetValue<long>(out var n) && n >= Min && n <= Max,
            "boolean" => value.TryGetValue<bool>(out _),
            _ => value.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) && s.Length <= Max &&
                (Name == "humanWords" || !s.Any(char.IsControl))
        };
    }

    private static Field Text(string name, int max = RelayLimits.MaxIdentifierLength) => new(name, "string", Max: max);
    private static Field Number(string name, long min, long max) => new(name, "integer", min, max);

    private static readonly Field[] Change =
    [
        Number("expectedVersion", 0, long.MaxValue), new("apply", "boolean"),
        Text("previewId", 64), Text("humanWords", RelayLimits.MaxDecisionHumanWordsLength)
    ];
    private static readonly Field[] Search = [Text("query", 100), Number("minutes", 1, 1440), Number("limit", 1, 20)];
    private static readonly Dictionary<string, Field[]> Fields = new(StringComparer.Ordinal)
    {
        [RelayTools.ManagerBrief] = [Text("boardId"), Number("limit", 1, 10)],
        [RelayTools.DecisionList] = [Text("boardId"), Text("taskId"), Text("blockerId"), Number("limit", 1, 10)],
        [RelayTools.DecisionAnswer] = [Text("boardId"), Text("taskId"), Text("ownerSessionId"), Text("blockerId"), Text("option", 100), .. Change],
        [RelayTools.TaskDuplicates] = [Text("boardId"), Text("title", 256), Number("limit", 1, 10)],
        [RelayTools.AssignmentSuggest] = [Text("boardId"), Text("taskId"), Number("limit", 1, 10)],
        [RelayTools.StandingReview] = [Text("boardId")],
        [RelayTools.RepositoryList] = [],
        [RelayTools.IncidentList] = [Number("limit", 1, 16)],
        [RelayTools.EfficiencyReport] = [],
        [RelayTools.ActivitySearch] = Search,
        [RelayTools.LogSearch] = Search,
        [RelayTools.AnalyticsCompare] = [Number("days", 1, 14), Text("report")],
        [RelayTools.SupportReport] = [],
        [RelayTools.NodeStatus] = [Number("limit", 1, 16)],
        [RelayTools.SettingsGet] = [],
        [RelayTools.SettingsUpdate] =
        [
            .. Change, Number("archiveAfterDays", 0, RelayLimits.MaxArchiveAfterDays), Number("backgroundRetentionDays", 0, 3650),
            Number("snoozeBoundaries", 1, RelayLimits.MaxAttentionSnoozeBoundaries), Number("attentionMaxHoldMinutes", 1, RelayLimits.MaxAttentionMaxHoldMinutes)
        ]
    };

    public static bool Contains(string tool) => Fields.ContainsKey(tool);

    internal static Dictionary<string, object> Properties(RelayTool tool)
    {
        var properties = new Dictionary<string, object> { ["repositoryId"] = Text("repositoryId").Schema };
        if (tool.IsMutation) properties.Add("requestId", Text("requestId").Schema);
        foreach (var field in Fields[tool.Name]) properties.Add(field.Name, field.Schema);
        return properties;
    }

    // Only the adapter envelope and the fields for this operation may reach the router.
    public static string? InvalidField(RelayTool tool, JsonObject args)
    {
        var fields = Fields[tool.Name];
        foreach (var (key, node) in args)
        {
            if (key is "repositoryId" or "requestId" or "sessionId" or "sessionToken" or "actingSessionId" or "actingSessionToken"
                or "callOrigin" or "watcherReadReason" or "backgroundCall") continue;
            var field = Array.Find(fields, item => item.Name == key);
            if (field is null || node is not JsonValue value || !field.Accepts(value)) return key;
        }
        foreach (var key in tool.RequiredFields)
            if (args[key] is null) return key;
        if (args["apply"]?.GetValue<bool>() == true)
        {
            if (args["previewId"] is null) return "previewId";
            if (args["humanWords"] is null) return "humanWords";
        }
        return null;
    }
}
