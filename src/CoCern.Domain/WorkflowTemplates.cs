using System.Text.Json.Nodes;
using CoCern.Contracts;
using CoCern.Domain.State;
using static CoCern.Contracts.RelayErrorCodes;
using static CoCern.Domain.JsonFields;
using static CoCern.Domain.Replies;

namespace CoCern.Domain;

/// <summary>Board notes hold portable definitions. Expansion is read-only. Each creation
/// still goes through a separate, ordinary task_update with its own request and version.</summary>
internal static class WorkflowTemplates
{
    private const string Prefix = "template/";
    private const string Example = "delivery";

    private static JsonObject Delivery() => JsonNode.Parse("""
        {"steps":[
          {"id":"implement","goal":"Implement the requested change","acceptance":"Report the implementation commits and how they meet the request."},
          {"id":"review","goal":"Independently review the implementation","acceptance":"Record the reviewed revisions, findings and evidence.","dependsOn":["implement"]},
          {"id":"correct","goal":"Resolve review findings","acceptance":"Report fixes or explain why no changes were needed.","dependsOn":["review"]},
          {"id":"integrate","goal":"Integrate the reviewed change within the approved scope","acceptance":"Identify the integrated revision and outstanding follow-up.","dependsOn":["correct"]}
        ]}
        """)!.AsObject();

    private static bool Key(string id) => id.Length is > 0 and <= RelayLimits.MaxTemplateName &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool Identifier(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var id) &&
        !string.IsNullOrWhiteSpace(id) && id.Length <= RelayLimits.MaxIdentifierLength && !id.Any(char.IsControl);

    private static RelayReply Invalid(string reason) => Error(InvalidArguments, new { field = "template", reason });

    public static RelayReply? CheckSave(string id, JsonNode? content)
    {
        // Other shared notes are opaque, even if their IDs happen to use the same prefix.
        if (!id.StartsWith(Prefix, StringComparison.Ordinal) || content is not JsonObject definition || !definition.ContainsKey("steps"))
            return null;
        var name = id[Prefix.Length..];
        if (!Key(name) || name == Example) return Invalid("Choose a short template name other than delivery.");
        return Validate(definition);
    }

    private static RelayReply? Validate(JsonObject definition)
    {
        if (ByteSize(definition) > RelayLimits.MaxSharedNoteBytes)
            return Invalid("The template must fit in one shared note.");
        if (definition.Count != 1 || definition["steps"] is not JsonArray steps || steps.Count is < 1 or > RelayLimits.MaxTemplateSteps)
            return Invalid($"Use 1 to {RelayLimits.MaxTemplateSteps} ordered steps.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in steps)
        {
            if (node is not JsonObject step || step.Any(pair => pair.Key is not ("id" or "goal" or "acceptance" or "dependsOn" or "resources" or "restoration" or "stopCondition")))
                return Invalid("Unexpected step or field.");
            var id = Text(step, "id");
            if (!Key(id) || seen.Contains(id)) return Invalid("Use unique short ASCII step IDs.");
            foreach (var field in new[] { "goal", "acceptance", "restoration", "stopCondition" })
                if ((field is "goal" or "acceptance" || step.ContainsKey(field)) && string.IsNullOrWhiteSpace(Text(step, field)))
                    return Invalid($"Missing {field} for {id}.");
            foreach (var field in new[] { "dependsOn", "resources" })
            {
                if (!step.ContainsKey(field)) continue;
                if (step[field] is not JsonArray items || !items.All(Identifier) || Strings(items).Distinct(StringComparer.Ordinal).Count() != items.Count)
                    return Invalid($"Use distinct identifiers for {id}.{field}.");
                if (field == "dependsOn" && !Strings(items).All(seen.Contains))
                    return Invalid($"Dependencies of {id} must name earlier steps.");
            }
            if (TaskWorkflow.Validate(Workflow(step, "preview", "preview", "preview", null), null, false) is not null)
                return Invalid($"Invalid workflow for {id}.");
            seen.Add(id);
        }
        return null;
    }

    public static RelayReply Read(BoardState board, JsonObject args)
    {
        if (args["template"] is not JsonObject options ||
            options.Any(pair => pair.Key is not ("name" or "definition" or "prefix" or "target" or "authorityRef" or "workers")))
            return Invalid("Supply a template object.");
        if (options.Count == 0)
        {
            var names = board.Notes.Where(pair => pair.Key.StartsWith(Prefix, StringComparison.Ordinal) &&
                    pair.Value is JsonObject note && new ContextNote(note).Content is JsonObject content && content["steps"] is JsonArray)
                .Select(pair => pair.Key[Prefix.Length..]).Where(name => Key(name) && name != Example)
                .Order(StringComparer.Ordinal).Prepend(Example).ToArray();
            var cursor = (int)Math.Clamp(Number(args, "cursor"), 0, names.Length);
            var limit = (int)Math.Clamp(Number(args, "limit", RelayLimits.MaxTemplatePage), 1, RelayLimits.MaxTemplatePage);
            return Ok(new { names = names.Skip(cursor).Take(limit), nextCursor = cursor + limit < names.Length ? cursor + limit : (int?)null });
        }

        if (args.ContainsKey("cursor") || args.ContainsKey("limit")) return Invalid("Paging is for listing templates only.");
        var name = Text(options, "name");
        if (!Key(name)) return Invalid("Provide a template name.");
        long version = 0;
        JsonObject definition;
        if (options.ContainsKey("definition"))
        {
            if (options["definition"] is not JsonObject inline) return Invalid("Supply a definition with steps.");
            definition = inline;
        }
        else if (name == Example) definition = Delivery();
        else
        {
            if (board.Notes[Prefix + name] is not JsonObject json) return Error(NotFound);
            var note = new ContextNote(json);
            if (note.Content is not JsonObject stored) return Invalid("This note is not a workflow template.");
            definition = stored;
            version = note.Version;
        }
        if (Validate(definition) is { } invalid) return invalid;
        if (options.All(pair => pair.Key is "name" or "definition"))
            return Bound(Ok(new { name, version, definition }));

        var prefix = Text(options, "prefix");
        var target = Text(options, "target");
        var authority = Text(options, "authorityRef");
        if (!Key(prefix) || string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(authority))
            return Invalid("Supply a short prefix, target and existing authority reference.");
        var steps = definition["steps"]!.AsArray().OfType<JsonObject>().ToArray();
        var workers = options["workers"] as JsonObject;
        if (options.ContainsKey("workers") && (workers is null || workers.Any(pair => !Identifier(pair.Value) || !steps.Any(step => Text(step, "id") == pair.Key))))
            return Invalid("Map only defined step IDs to nonblank session IDs.");

        var requests = new JsonArray();
        foreach (var step in steps)
        {
            var id = Text(step, "id");
            var taskId = prefix + "-" + id;
            if (board.Task(taskId) is not null || board.IsArchived(taskId))
                return Invalid($"Task ID {taskId} already exists. Use a fresh prefix.");
            var workflow = Workflow(step, prefix, target, authority, workers?[id]);
            if (TaskWorkflow.Validate(workflow, null, false) is not null) return Invalid($"Invalid generated workflow for {id}.");
            requests.Add(new JsonObject
            {
                ["boardId"] = Text(args, "boardId", "default"),
                ["taskId"] = taskId, ["expectedVersion"] = 0, ["workflow"] = workflow
            });
        }
        return Bound(Ok(new { name, version, previewOnly = true, tool = RelayTools.TaskUpdate, requests }));
    }

    private static RelayReply Bound(RelayReply reply) => FitsWire(reply, RelayLimits.AggregateReplyBytes)
        ? reply : Error(PayloadTooLarge, new { field = "template", reason = "Shorten the definition or target." });

    private static JsonObject Workflow(JsonObject step, string prefix, string target, string authority, JsonNode? worker)
    {
        var dependencies = new JsonArray();
        foreach (var id in Strings(step["dependsOn"])) dependencies.Add(prefix + "-" + id);
        var flow = new JsonObject
        {
            ["state"] = "ready",
            ["packet"] = new JsonObject
            {
                ["goal"] = Text(step, "goal"), ["target"] = target, ["authorityRef"] = authority,
                ["resources"] = step["resources"]?.DeepClone() ?? new JsonArray(),
                ["restoration"] = Text(step, "restoration", "Restore any temporary changes and report the result."),
                ["stopCondition"] = Text(step, "stopCondition", "Stop if scope, permission or required resources are uncertain.")
            },
            ["criteria"] = new JsonArray(new JsonObject
            {
                ["id"] = "acceptance", ["description"] = Text(step, "acceptance"), ["result"] = "not_run"
            }),
            ["blockers"] = new JsonArray(), ["dependsOn"] = dependencies
        };
        if (worker is not null) flow["targetSessionId"] = worker.DeepClone();
        return flow;
    }
}
