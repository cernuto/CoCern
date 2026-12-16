using CoCern.Contracts.Dashboard;

namespace CoCern.Contracts;

/// <summary>Argument property schemas per tool. Serialized as JSON Schema by <see cref="RelayToolCatalog.InputSchema"/>.</summary>
internal static class ToolSchemas
{
    private static readonly string[] ForwardingFields = ["repositoryId", "sessionId", "sessionToken", "requestId"];

    /// <summary>
    /// The session envelope and required operation fields plus common chat coordination, delta paging and workflow arguments.
    /// Tool definitions sit in every agent's context on every turn, so a forwarding client advertises this subset.
    /// </summary>
    public static Dictionary<string, object> ForwardingProperties(RelayTool tool)
    {
        if (OperatorTools.Contains(tool.Name)) return OperatorTools.Properties(tool);
        var all = Properties(tool.Name);
        string[] extra = tool.Name switch
        {
            RelayTools.SessionContextPut => ["contextId", "expectedVersion", "patch", "forget"],
            RelayTools.SessionContextGet => ["contextId", "taskId", "entryId", "entryVersion", "contextGeneration", "part", "contextCursor", "limit"],
            RelayTools.SessionContextSearch => ["contextId", "query", "limit"],
            RelayTools.EventWait => ["kind", "taskId", "resourceId", "generation", "peerSessionId", "replyTo", "expiresAt", "boardId"],
            RelayTools.Peers => ["name", "ref"],
            RelayTools.ChatDirectory => ["targetSessionId"],
            RelayTools.SessionOpen => ["machineId", "label"],
            RelayTools.SessionBind => ["binding", "label", "machineId"],
            RelayTools.SessionLabelSet => ["label"],
            RelayTools.TaskGet => ["boardId", "taskId", "section", "draft", "template", "factKey", "nativeGoal", "sinceRevision", "snapshotRevision", "cursor", "limit", "openOnly", "includeDetails", "snapshotTag"],
            RelayTools.WorkerList => ["includeStale", "cursor", "limit", "snapshotTag"],
            RelayTools.TaskUpdate => ["boardId", "taskId", "expectedVersion", "workflow", "handoff", "nativeGoal", "reviewFinding", "actionReports", "includeNextWork", "usage", "attention", "presentStanding"],
            RelayTools.ContextPut or RelayTools.ContextGet => ["boardId"],
            RelayTools.TaskClaim => ["attention", "presentStanding"],
            RelayTools.ActionReport => ["outcome", "review", "attention", "presentStanding"],
            RelayTools.SendMessage => ["text", "recipientSessionId", "taskId", "replyTo", "ackMessageIds", "supersede", "wake"],
            RelayTools.CheckInbox => ["cursor", "limit", "presentStanding"],
            RelayTools.GetStatus => ["managerHistoryBefore", "managerHistoryOnly", "statusTag", "attentionDetail"],
            RelayTools.ControlRequest => ["targetSessionId", "expectedManagerGeneration", "humanWords", "idleMinutes", "labelPrefix", "allSessions"],
            RelayTools.Ack => ["messageId", "messageIds", "waitingFor"],
            RelayTools.ClaimRenew => ["resourceId", "generation", "taskId", "claimGeneration", "leaseSeconds"],
            RelayTools.ClaimRelease => ["resourceId", "generation", "taskId", "claimGeneration", "expectedVersion"],
            RelayTools.StandingPropose => ["line", "grant", "goalTaskId"],
            RelayTools.RecordDecision => ["proposalId", "taskId", "expectedVersion", "participants", "expiresAt"],
            RelayTools.StandingPut => ["lines", "grants", "remove", "approve", "settings"],
            RelayTools.Search => ["kinds", "status", "similar"],
            RelayTools.AttentionRespond => ["itemId", "itemIds", "until"],
            RelayTools.AnalyticsQuery => ["params", "sql", "reports", "ifNoneMatch", "includeDetails"],
            RelayTools.OrderPut => ["expiresAt", "expectedRevision"],
            RelayTools.DocSearch => ["query", "repository", "repositories", "spec", "path"],
            RelayTools.DocSection => ["repository", "maxTokens", "expectedCommit"],
            RelayTools.DocSync => ["branch"],
            RelayTools.ConnectApp => ["admin"],
            _ => []
        };
        var properties = ForwardingFields.Concat(tool.RequiredFields).Concat(extra).Distinct(StringComparer.Ordinal).ToDictionary(field => field, field => all[field]);
        // The envelope repeats on every tool, so it is advertised without its length bounds; the hub enforces them.
        foreach (var field in ForwardingFields) properties[field] = new { type = "string", description = EnvelopeDescription(field) };
        // A chat keeps one session, so session_open says what its requestId buys: a retried open returns that session, never a second one.
        if (tool.Name == RelayTools.SessionOpen) properties["requestId"] = new { type = "string", description = SessionOpenRequestId };
        // session_bind's description says what its optional fields do, so they are advertised by type; InputSchema describes them in full.
        if (tool.Name == RelayTools.SessionBind)
        {
            properties["binding"] = new { type = "object" };
            properties["label"] = new { type = "string" };
            properties["machineId"] = new { type = "string" };
        }
        // ack's description says what waitingFor does, so it is advertised by type; InputSchema gives the rest.
        if (tool.Name == RelayTools.Ack) properties["waitingFor"] = new { type = "string" };
        // Standing items are advertised by shape only; InputSchema gives their limits.
        if (tool.Name is RelayTools.StandingPropose or RelayTools.StandingPut)
            foreach (var field in properties.Keys.ToArray())
                if (CompactStanding(field) is { } compact) properties[field] = compact;
        // Only the milestone call advertises a compact usage entry: adding it to action_report too would exceed the 20,000-character
        // forwarding budget (20,034). The hub still accepts usage on action_report, and InputSchema lists it there in full.
        if (properties.ContainsKey("usage")) properties["usage"] = new { type = "object", description = "Optional {inputTokens,outputTokens}." };
        if (tool.Name == RelayTools.TaskUpdate)
            properties["handoff"] = new { type = "object", description = "Standalone. Owner: {nextStep,checkout,recipientSessionId?}. Recipient: {confirmRevision,checkout}. See cocern://workflow." };
        // Search is advertised by shape, without status or limit (default 3 hits); InputSchema gives them and the length and kind limits.
        if (tool.Name == RelayTools.Search)
        {
            // A read is never deduplicated, so its forwarding copy leaves out requestId.
            properties.Remove("requestId");
            properties["query"] = new { type = "string" };
            properties["kinds"] = new { type = "array", items = new { type = "string" } };
            properties["status"] = new { type = "string" };
            properties["similar"] = new { type = "boolean", description = "Suggest similar tasks." };
        }
        // Attention answers are advertised by type; InputSchema gives the ID bound and the until format.
        if (tool.Name == RelayTools.AttentionRespond)
        {
            properties["itemId"] = new { type = "string", description = "ID from a current offer or get_status attentionDetail preview. Inspect scope first; never guess an ID." };
            properties["itemIds"] = new { type = "array", items = new { type = "string" } };
            properties["action"] = new { type = "string", @enum = AttentionActions.All };
            properties["until"] = new { type = "string", description = "Optional ISO time for later." };
        }
        // Analytics is advertised by shape with the query names; InputSchema gives the limits. It is a read by the administrator token,
        // so its forwarding copy leaves out requestId and the session handle.
        if (tool.Name == RelayTools.AnalyticsQuery)
        {
            properties.Remove("requestId"); properties.Remove("sessionId"); properties.Remove("sessionToken");
            properties["name"] = new { type = "string", @enum = AnalyticsQueryNames.All.Append(AnalyticsQueryNames.AdHocSql).Append("batch").ToArray() };
            properties["params"] = new { type = "object", description = "Optional {days}." };
            properties["sql"] = new { type = "string", description = "SELECT, with name sql." };
            properties["reports"] = new { type = "array", items = new { type = "string" }, description = "Batch names; default first row." };
            properties["ifNoneMatch"] = new { type = "string", description = "Prior batch etag." };
            properties["includeDetails"] = new { type = "boolean", description = "All batch rows." };
        }
        // Orders are advertised by shape with the trigger and action names; InputSchema gives the limits. The administrator token is the
        // authority, so the forwarding copy leaves out the session handle.
        if (tool.Name is RelayTools.OrderPut or RelayTools.OrderRemove)
        {
            properties.Remove("sessionId"); properties.Remove("sessionToken");
            properties["orderId"] = new { type = "string" };
            if (tool.Name == RelayTools.OrderPut)
            {
                properties["trigger"] = new { type = "object", description = "{on:" + string.Join("|", OrderTriggers.All) + ",taskId|resourceId}" };
                properties["actions"] = new { type = "array", description = "[{do:" + string.Join("|", OrderActions.All) + ",taskId?,sessionId?,note?}]" };
                properties["expiresAt"] = new { type = "string" };
                properties["expectedRevision"] = new { type = "integer" };
            }
        }
        // Doc tools act by the client token, scoped by its repositories: no session handle. The two reads leave out requestId; doc_sync is
        // a mutation (it can change the followed branch) and keeps it. Fields carry short descriptions, since a client that defers tools
        // shows the model little else. doc_search leaves out limit (default 5); InputSchema gives it and every length bound.
        if (tool.Name is RelayTools.DocSearch or RelayTools.DocSection or RelayTools.DocSync)
        {
            if (!tool.IsMutation) properties.Remove("requestId");
            properties.Remove("sessionId"); properties.Remove("sessionToken");
            foreach (var field in properties.Keys.Where(field => field is not ("repositoryId" or "requestId" or "maxTokens" or "expectedCommit" or "repositories")).ToArray())
                properties[field] = new { type = "string", description = CompactDoc(tool.Name, field) };
        }
        // Administrator-only tools are listed only beside every worker tool, which already describes the envelope, so they advertise it by
        // type only. Without a session they leave out the session token; control_request keeps sessionId, the session a cancel targets.
        if (tool.AdministratorOnly)
        {
            foreach (var field in ForwardingFields.Where(properties.ContainsKey)) properties[field] = new { type = "string" };
            if (!tool.RequiresSession) { properties.Remove("sessionToken"); if (tool.Name != RelayTools.ControlRequest) properties.Remove("sessionId"); }
        }
        // Reads, so nothing in them is kept for replay.
        if (tool.Name is RelayTools.HubDiagnose or RelayTools.AddPc) properties.Remove("requestId");
        if (tool.Name == RelayTools.ControlRequest)
        {
            properties["targetSessionId"] = new { type = "string" };
            properties["expectedManagerGeneration"] = new { type = "integer" };
            properties["humanWords"] = new { type = "string" };
        }
        // Keep the added status cursor within the forwarding catalog budget; the full schema retains envelope descriptions.
        if (tool.Name is RelayTools.WorkerList or RelayTools.TaskGet)
        {
            foreach (var field in ForwardingFields) properties[field] = new { type = "string" };
            properties.Remove("requestId");
            properties["snapshotTag"] = new { type = "string" };
            foreach (var field in new[] { "includeStale", "includeDetails", "openOnly" })
                if (properties.ContainsKey(field)) properties[field] = new { type = "boolean" };
        }
        if (tool.Name == RelayTools.TaskGet)
        {
            properties["boardId"] = new { type = "string", description = "Optional; defaults to default." };
            properties["includeDetails"] = new { type = "boolean", description = "Board list only; omit with taskId, section or sinceRevision, even when false." };
            properties["openOnly"] = new { type = "boolean", description = "Board list only." };
            properties["snapshotTag"] = new { type = "string", description = "Board-list continuation only." };
        }
        if (tool.Name is RelayTools.TaskUpdate or RelayTools.ContextPut or RelayTools.ContextGet)
            properties["boardId"] = new { type = "string" };
        if (tool.Name == RelayTools.GetStatus)
        {
            foreach (var field in ForwardingFields) properties[field] = new { type = "string" };
            // Status reads are not deduplicated; as with the other compact reads, omit the unused request ID.
            properties.Remove("requestId");
            properties["managerHistoryBefore"] = new { type = "integer" };
            properties["managerHistoryOnly"] = new { type = "boolean" };
            properties["statusTag"] = new { type = "string" };
            properties["attentionDetail"] = new { type = "boolean", description = "Read-only pending-work details and full current offer preview; never reserves or accepts work." };
        }
        // A read, so it leaves out requestId; its description says what the two fields do.
        if (tool.Name == RelayTools.Peers)
        {
            properties.Remove("requestId");
            properties["name"] = new { type = "string" };
            properties["ref"] = new { type = "string" };
        }
        // Each boundary tool advertises the attention opt-out with a short description; InputSchema gives the full one.
        if (properties.ContainsKey("attention")) properties["attention"] = new { type = "boolean", description = "false: no attention offer." };
        // The same budget leaves room only for typed names of workflow dependsOn and packet.resources; InputSchema describes them in full.
        if (properties.ContainsKey("workflow")) properties["workflow"] = WorkflowSchema(compact: true);
        if (properties.ContainsKey("presentStanding")) properties["presentStanding"] = new { type = "boolean" };
        // session_open describes the shared envelope once; avoid repeating it on every tool so operation requirements fit the compact catalog.
        if (tool.Name != RelayTools.SessionOpen)
            foreach (var field in ForwardingFields.Where(properties.ContainsKey)) properties[field] = new { type = "string" };
        return properties;
    }

    public static Dictionary<string, object> Properties(string tool)
    {
        if (OperatorTools.Contains(tool) && RelayToolCatalog.TryGet(tool, out var definition)) return OperatorTools.Properties(definition);
        var properties = new Dictionary<string, object>
        {
            ["repositoryId"] = new { type = "string", maxLength = RelayLimits.MaxIdentifierLength, description = EnvelopeDescription("repositoryId") },
            ["boardId"] = new { type = "string", maxLength = RelayLimits.MaxIdentifierLength, description = "Optional board ID; defaults to default." },
            ["sessionId"] = new { type = "string", maxLength = RelayLimits.MaxIdentifierLength, description = EnvelopeDescription("sessionId") },
            ["sessionToken"] = new { type = "string", maxLength = RelayLimits.MaxIdentifierLength, description = EnvelopeDescription("sessionToken") },
            ["requestId"] = new { type = "string", maxLength = RelayLimits.MaxIdentifierLength, description = EnvelopeDescription("requestId") },
            ["expectedVersion"] = new { type = "integer", minimum = 0 },
            ["taskId"] = new { type = "string" },
            ["resourceId"] = new { type = "string" },
            ["resourceIds"] = new { type = "array", items = new { type = "string" }, maxItems = RelayLimits.MaxClaimResources },
            ["actionId"] = new { type = "string" },
            ["recipientSessionId"] = new { type = "string" },
            ["cursor"] = new { type = "integer", minimum = 0, description = "Numeric continuation returned by a bounded list." },
            ["limit"] = new { type = "integer", minimum = 1, maximum = RelayLimits.MaxPageSize },
            ["partOffset"] = new { type = "integer", minimum = 0, description = "A truncated item's nextPartOffset; keep its cursor." }
        };
        void Text(string field, string description) => properties[field] = new { type = "string", description };
        void Integer(string field, string description) => properties[field] = new { type = "integer", minimum = 0, description };
        void Object(string field, string description) => properties[field] = new { type = "object", additionalProperties = true, description };
        void Array(string field, string description) => properties[field] = new { type = "array", items = new { type = "object", additionalProperties = true }, description };
        Text("machineId", "Reported machine or registered tool-host identity; not a permission grant.");
        switch (tool)
        {
            case RelayTools.SessionContextPut:
            case RelayTools.SessionContextGet:
            case RelayTools.SessionContextSearch:
                Text("contextId", "Stable retained collection ID, separate from sessionId; lowercase ASCII ID, at most 64 characters.");
                Text("entryId", "Entry ID within the selected collection.");
                Integer("entryVersion", "Exact retained version; preserve it for all part reads.");
                Text("contextGeneration", "Generation returned with the entry, required with an exact entryVersion; fences database reset/recreation.");
                Integer("part", "Zero-based bounded text part; default 0.");
                Text("contextCursor", "Opaque discovery continuation; restart on ContextListRestartRequired.");
                Text("query", "Plain words to search in this context only.");
                properties["patch"] = new
                {
                    type = "object", additionalProperties = true,
                    description = "Repository-shared title/summary/nextSteps/taskIds/pinnedEntryIds/upserts/deleteEntryIds. At most 8 entry changes and 32 KiB.",
                    properties = new
                    {
                        upserts = new
                        {
                            type = "array", maxItems = SessionContextLimits.Changes,
                            items = new
                            {
                                type = "object", required = new[] { "entryId", "kind", "title", "text" },
                                properties = new
                                {
                                    entryId = new { type = "string" }, kind = new { type = "string" },
                                    title = new { type = "string" }, text = new { type = "string" },
                                    sourceRefs = new { type = "array", items = new { type = "string" } },
                                    source = SourceSchema(requirePath: true),
                                    reopenIf = new
                                    {
                                        type = "object", additionalProperties = false, minProperties = 1,
                                        description = "Decisions only. Either automatic trigger can flag reconsideration on read. A reason alone is a manual reminder.",
                                        properties = new
                                        {
                                            sourceChanged = new { type = "boolean", @enum = new[] { true }, description = "Requires source. Watch the file on the configured branch." },
                                            onOrAfter = new { type = "string", description = "UTC date YYYY-MM-DD." },
                                            reason = new { type = "string", minLength = 1, maxLength = 256 }
                                        }
                                    }
                                }
                            }
                        }
                    }
                };
                properties["forget"] = new { type = "boolean", description = "Delete the collection explicitly, exclusive with patch; expectedVersion required." };
                break;
            case RelayTools.EventWait:
                properties["action"] = new { type = "string", @enum = new[] { "register", "cancel", "read" } };
                properties["waitId"] = new { type = "string", minLength = 1, maxLength = 128 };
                properties["kind"] = new { type = "string", @enum = new[] { "task_completed", "claim_released", "peer_reply" } };
                properties["generation"] = new { type = "integer", minimum = 1 };
                properties["peerSessionId"] = new { type = "string", minLength = 1, maxLength = 128 };
                properties["replyTo"] = new { type = "string", minLength = 1, maxLength = 128 };
                properties["expiresAt"] = new { type = "string", format = "date-time", description = "Absolute deadline, at most one hour ahead; reuse unchanged on retry." };
                break;
            case RelayTools.GetStatus:
                properties["attentionDetail"] = new { type = "boolean", description = "Read-only pending-work details and full current offer preview; never reserves or accepts work." };
                properties["statusTag"] = new { type = "string", maxLength = 64, description = "Opt in with an empty string; echo the returned tag for freshly authorized unchanged status. Missing tags mean full reads." };
                properties["managerHistoryBefore"] = new { type = "integer", minimum = 0, description = "Administrator-only: read manager selections older than this generation." };
                properties["managerHistoryOnly"] = new { type = "boolean", description = "Reserve this read for the visible manager summary and administrator history, omitting cancellation requests. Administrators also get the action log. Use when ordinary status omits manager or manager.historyReadRequired is true. Retain the incoming cursor for history continuation." }; break;
            case RelayTools.ChatDirectory:
                properties["targetSessionId"] = new { type = "string", maxLength = RelayLimits.MaxIdentifierLength, description = "Optional chat in this repository. Show its capability evidence." };
                break;
            case RelayTools.WorkerList:
                properties["includeStale"] = new { type = "boolean", description = "Full directory rows, including stale entries and bindings." };
                properties["snapshotTag"] = new { type = "string", maxLength = 64, description = "Echo with a compact list continuation; restart on ListRestartRequired." }; break;
            case RelayTools.Peers:
                properties["name"] = new { type = "string", maxLength = RelayLimits.MaxIdentifierLength, description = "A chat's whole name, ignoring case. Leave out to list." };
                properties["ref"] = new { type = "string", maxLength = RelayLimits.MaxIdentifierLength, description = "A ref from an earlier choice, valid only while that chat's session is current." }; break;
            case RelayTools.SessionOpen:
                Text("label", "Display label for this chat's session."); properties["requestId"] = new { type = "string", maxLength = RelayLimits.MaxIdentifierLength, description = SessionOpenRequestId }; Object("binding", "Reported configured Roslyn/Visual Studio binding and source identity."); break;
            case RelayTools.SessionBind:
                Object("binding", "Reported configured Roslyn/Visual Studio binding; update under expectedVersion. Left out or null, the current binding stays."); Text("label", "New display label for this session, such as its chat's title."); Text("availability", "Reported current worker availability."); Integer("freshnessSeconds", "Freshness duration, at most 600 seconds."); break;
            case RelayTools.SessionLabelSet:
                properties["label"] = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxIdentifierLength, description = "This chat's current title, as a nonempty single-line display label." };
                return properties.Where(field => field.Key is "repositoryId" or "sessionId" or "sessionToken" or "requestId" or "label")
                    .ToDictionary(field => field.Key, field => field.Value);
            case RelayTools.TaskGet:
                Object("nativeGoal", "Optional current native goal observation {objective,observedAt} on section resume.");
                Object("draft", "Optional read-only assignment preview {goal,target?,acceptance?}. Omit taskId, section and paging. Returns one suggested clarification or null.");
                Object("template", "List {}, read {name} or preview task_update calls {name,prefix,target,authorityRef,workers?}. Save via context_put template/<name>.");
                properties["taskId"] = new { type = "string", maxLength = RelayLimits.MaxIdentifierLength, description = "Omit for a bounded board list or delta." };
                properties["section"] = new { type = "string", @enum = new[] { "brief", "resume", "outcomes", "reviewBrief", "reviewHistory", "reviewPacket", "facts", "messages", "reports", "actions", "attemptHistory", "workflow", "standing", "handoff", "evidence", "delegation", "conflicts", "why", "timeline", "checkpoint", "graph", "preflight", "stale", "replay" }, description = "Start with brief, resume for goals, reviewBrief for independent review. graph traces dependencies, stale checks scope drift (both allow omitted taskId). preflight checks candidate chats. replay reads historical state. timeline lists events. checkpoint aids recovery. Omit taskId for standing, conflicts and why." };
                Integer("sinceRevision", "Board delta checkpoint; omit taskId. Save snapshotRevision only after all pages.");
                Integer("snapshotRevision", "Pinned revision from the first delta page; a concurrent change returns DeltaRestartRequired.");
                properties["cursor"] = new { type = "integer", minimum = 0, description = "Continuation from a bounded list; keep the same sinceRevision and snapshotRevision." };
                properties["openOnly"] = new { type = "boolean", description = "Board list only: omit safely completed tasks. Omit this field with taskId, section or sinceRevision, even when false." };
                properties["includeDetails"] = new { type = "boolean", description = "Board list only: return full summaries. Omit this field with taskId, section or sinceRevision, even when false." };
                properties["snapshotTag"] = new { type = "string", maxLength = 64, description = "Board-list continuation only; omit with taskId, section or sinceRevision. Restart on ListRestartRequired." };
                Text("factKey", "Key for facts, packet ID for reviewPacket, SHA/path/path:line for why, filter for timeline, optional ISO timestamp for replay or session ID for preflight."); break;
            case RelayTools.TaskUpdate:
                properties["parentTaskId"] = new { type = new[] { "string", "null" }, description = "Delegating task on this board; null clears the link." };
                Object("patch", "Shared task facts; cannot overwrite coordination ownership/version internals.");
                Object("nativeGoal", "Optional live claim owner's observation {objective,observedAt} of its active native goal. Evidence only.");
                Object("reviewFinding", "Finding on an earlier review of this task: stable id, packetId from reviewHistory, description, presence (present, absent, uncertain) and evidence reference or reason for uncertainty. Repeated identical findings are retained once.");
                Object("handoff", "Standalone update. Owner publishes {recipientSessionId?,nextStep,checkout,contextRef?}. Recipient confirms {confirmRevision,checkout}; the next claim holder may confirm an undirected checkpoint. Checkout: machine,location,commit,observedAt, optional branch,sharedRef,aheadOfSharedRef,dirty,localOnly. contextRef is an exact repository retained-entry part URI. Read task_get section handoff.");
                properties["notes"] = new { description = "Bounded authored task notes, at most 16 KiB with task patch." };
                Text("message", "Task conversation message committed with this milestone."); Array("actionReports", "Action reports committed with the milestone. A source review uses the same review object as action_report.");
                properties["workflow"] = WorkflowSchema();
                properties["includeNextWork"] = new { type = "boolean", description = "Also return an advisory nextWork offer; it acquires no claim and authorizes no execution." };
                properties["usage"] = UsageSchema();
                properties["attention"] = AttentionOptOut();
                break;
            case RelayTools.TaskClaim:
            case RelayTools.ClaimAcquire:
                Integer("leaseSeconds", "Advisory lease from 1 to 1800 seconds; default 120.");
                if (tool == RelayTools.TaskClaim) properties["attention"] = AttentionOptOut();
                break;
            case RelayTools.ClaimRenew:
            case RelayTools.ClaimRelease:
                Integer("generation", "Required current resource grant generation when resourceId is supplied.");
                Integer("claimGeneration", "Required current task claim generation when taskId is supplied instead of resourceId.");
                if (tool == RelayTools.ClaimRelease) Integer("expectedVersion", "Required current task version when releasing taskId; omit for a resource release.");
                Integer("leaseSeconds", "Renewal lease from 1 to 1800 seconds; renew resource and task grants independently."); break;
            case RelayTools.ActionBegin:
                Text("inputFingerprint", "Stable identity of this action's intended inputs."); Text("triggerId", "Optional delivery trigger consumed by this action."); Integer("attempt", "Explicit next attempt number after a resolved prior attempt.");
                properties["requiresRestoration"] = new { type = "boolean" }; properties["explicitRetry"] = new { type = "boolean" }; break;
            case RelayTools.ActionReport:
                Object("review", "Source review: full commit SHA, branch, conclusion, optional full baseCommit for the exact diff, and optional positive pullRequest number. The reporting session identifies the reviewer.");
                properties["attempt"] = new { type = "integer", minimum = 1, description = "Required attempt returned by action_begin; do not infer a new attempt or replay the action." };
                properties["outcome"] = new { type = "string", @enum = ActionOutcomes.All.ToArray(), description = "Required for an ordinary report; authorized recover:true or restoration:accepted may omit it." };
                properties["restoration"] = new { type = "string", @enum = Restorations.Reported.ToArray() };
                properties["report"] = new { description = "Bounded reported evidence; not a claim that the relay performed or verified external execution." };
                properties["recover"] = new { type = "boolean", description = "Take over an action whose session is gone: an administrator, or its own principal once that claim lapsed. Without outcome it is abandoned." };
                properties["usage"] = UsageSchema(); properties["attention"] = AttentionOptOut(); break;
            case RelayTools.SendMessage:
                Text("text", "Message text, at most 8 KiB. Supply taskId for shared conversation, otherwise recipientSessionId for private delivery.");
                Text("replyTo", "Optional ID of the message this replies to; acknowledged if in your inbox.");
                properties["ackMessageIds"] = new { type = "array", items = new { type = "string" }, maxItems = RelayLimits.MaxAcknowledgedMessages, description = "Inbox message IDs this reply handles; acknowledged in the same call." };
                properties["supersede"] = new { type = "boolean", description = "For repeated status or heartbeats: replaces your earlier unread superseding message to this recipient." };
                properties["wake"] = new { type = "boolean", description = "false for status/FYI needing no action now: stored and read at the next wake, never wakes the recipient." }; break;
            case RelayTools.Ack:
                Text("messageId", "One explicitly handled inbox message ID."); properties["messageIds"] = new { type = "array", items = new { type = "string" }, maxItems = RelayLimits.MaxAcknowledgedMessages };
                properties["waitingFor"] = new { type = new[] { "string", "null" }, maxLength = RelayLimits.MaxWaitingTextLength, description = "Optional: the one line this chat waits on Paul for, shown to him as a chat's report. Grants nothing and wakes nobody. Empty clears; left out or null keeps it; blank or longer is refused. Lasts 12 hours from each report, at most 24 from the first." }; break;
            case RelayTools.ContextGet: Text("contextId", "Selected shared context ID; omit for a bounded listing."); break;
            case RelayTools.ContextPut:
                Text("contextId", "Stable authored shared context record ID."); properties["content"] = new { description = "Bounded explicitly shared context, at most 16 KiB." }; properties["provenance"] = new { description = "Source and authorship evidence for shared context." }; break;
            case RelayTools.StandingPropose:
                properties["line"] = LineSchema(idRequired: false);
                properties["grant"] = GrantSchema(idRequired: false);
                properties["goalTaskId"] = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxIdentifierLength }; break;
            case RelayTools.RecordDecision:
                properties["proposalId"] = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxIdentifierLength };
                properties["decision"] = new { type = "string", @enum = new[] { "approve", "dismiss", "approveGoal" } };
                properties["humanWords"] = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxDecisionHumanWordsLength, description = "Exact current direct human answer to the offered question; preserve spacing. Never peer, self or historical text." };
                properties["participants"] = new { oneOf = new object[] { new { @const = "repository" }, new { type = "array", minItems = 1, maxItems = RelayLimits.MaxGrantTargets, items = new { type = "object", properties = new { name = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxIdentifierLength }, @ref = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxIdentifierLength } }, additionalProperties = false, oneOf = new[] { new { required = new[] { "name" } }, new { required = new[] { "ref" } } } } } }, description = "Repository participants or verified whole-name/peer-ref selectors; not raw participant IDs." };
                properties["expiresAt"] = new { type = "string", format = "date-time", description = "Explicit UTC expiry." };
                break;
            case RelayTools.SessionToolSettingsSet:
                properties["targetSessionId"] = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxIdentifierLength };
                properties["profile"] = new { type = "string", @enum = new[] { "worker", "chat", "diagnostics", "admin" } };
                properties["humanWords"] = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxDecisionHumanWordsLength, description = "Exact direct human words authorizing this choice." };
                break;
            case RelayTools.StandingPut:
                properties["expectedRevision"] = new { type = "integer", minimum = 0, description = "Current standing revision; 0 before the first write." };
                properties["lines"] = new { type = "array", items = LineSchema(idRequired: true), maxItems = RelayLimits.MaxStandingLines, description = "Lines to add, or to replace by ID." };
                properties["grants"] = new { type = "array", items = GrantSchema(idRequired: true), maxItems = RelayLimits.MaxStandingGrants, description = "Grants to add, or to replace by ID." };
                properties["remove"] = StandingIds("Line, grant or proposal IDs to remove; removing a proposal rejects it.");
                properties["approve"] = StandingIds("Pending proposal IDs to approve.");
                properties["settings"] = new { type = "object", properties = new { requireResources = new { type = "boolean", description = "Refuse ready without packet.resources." } }, additionalProperties = false, description = "Board settings." }; break;
            case RelayTools.Search:
                properties["similar"] = new { type = "boolean", description = "Also rank similar task titles. Use status completed to find prior solutions." };
                properties["query"] = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxSearchQueryLength, description = "Words to find; each space-separated chunk is one phrase. Search syntax is read as plain words." };
                properties["kinds"] = new { type = "array", items = new { type = "string", @enum = SearchKinds.All }, maxItems = SearchKinds.All.Count, uniqueItems = true, description = "Kinds to search; default all." };
                properties["status"] = new { type = "string", maxLength = RelayLimits.MaxSearchStatusLength, description = "Only hits with this status, such as ready, blocked or completed." };
                properties["limit"] = new { type = "integer", minimum = 1, maximum = RelayLimits.MaxSearchResults, description = $"Most hits; default {RelayLimits.DefaultSearchResults}." }; break;
            case RelayTools.AttentionRespond:
                properties["itemId"] = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxIdentifierLength, description = "ID from a current attention offer or get_status attentionDetail preview. Inspect scope first; never guess an ID." };
                properties["itemIds"] = new { type = "array", minItems = 1, maxItems = RelayLimits.MaxAttentionItems, uniqueItems = true, items = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxIdentifierLength }, description = "Instead of itemId: answer these the same way; results has one row each." };
                properties["action"] = new { type = "string", @enum = AttentionActions.All, description = "later hides the item for a few replies, or until a time; accept and dismiss close it." };
                properties["until"] = new { type = "string", format = "date-time", description = "Optional future time when a later item returns." }; break;
            case RelayTools.AnalyticsQuery:
                properties["reports"] = new { type = "array", minItems = 1, maxItems = AnalyticsQueryNames.All.Count, uniqueItems = true, items = new { type = "string", @enum = AnalyticsQueryNames.All.ToArray() }, description = "Required with name batch; public reports only." };
                properties["ifNoneMatch"] = new { type = "string", minLength = 1, maxLength = 128, description = "Batch etag from the previous identical selection." };
                properties["includeDetails"] = new { type = "boolean", description = "Batch: include all bounded rows instead of the first row summary." };
                properties["name"] = new { type = "string", @enum = AnalyticsQueryNames.All.Append(AnalyticsQueryNames.AdHocSql).Append("batch").ToArray(), description = "A public query, batch with reports, or sql with the sql field." };
                properties["params"] = new { type = "object", properties = new { days = new { type = "integer", minimum = 1, maximum = RelayLimits.MaxAnalyticsPeriodDays, description = $"Days per compared period; default {RelayLimits.DefaultAnalyticsPeriodDays}." } }, additionalProperties = false, description = "Named query parameters." };
                properties["sql"] = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxAnalyticsSqlLength, description = "One SELECT over the analytics views; only with name sql, and only when the hub allows ad hoc SQL." }; break;
            case RelayTools.OrderPut:
                properties["orderId"] = OrderId();
                properties["expectedRevision"] = new { type = "integer", minimum = 0, description = "Optional current order revision, as get_status shows it; a stale one gets VersionConflict." };
                properties["trigger"] = new
                {
                    type = "object",
                    properties = new
                    {
                        on = new { type = "string", @enum = OrderTriggers.All, description = "workflow_completed and blocker_cleared name a taskId; claim_released names a resourceId." },
                        taskId = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxIdentifierLength, description = "A task on this board." },
                        resourceId = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxIdentifierLength, description = "A registered resource of this repository." }
                    },
                    required = new[] { "on" }, additionalProperties = false, description = "When the order runs; one order per trigger."
                };
                properties["actions"] = new
                {
                    type = "array", minItems = 1, maxItems = RelayLimits.MaxOrderActions,
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            @do = new { type = "string", @enum = OrderActions.All, description = "release_claims releases a task's claims; offer offers taskId to sessionId as next work; notify sends sessionId an attention item." },
                            taskId = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxIdentifierLength, description = "A task on this board; release_claims defaults to the trigger's task." },
                            sessionId = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxIdentifierLength, description = "The session to offer to or notify." },
                            note = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxOrderNoteLength, description = "Optional text for notify." }
                        },
                        required = new[] { "do" }, additionalProperties = false
                    },
                    description = "Coordination actions; never acceptance, grants or blocker changes."
                };
                properties["expiresAt"] = new { type = "string", format = "date-time", description = $"Optional future expiry, at most {RelayLimits.MaxOrderExpiryDays} days ahead; the hub's default otherwise." }; break;
            case RelayTools.OrderRemove:
                properties["orderId"] = OrderId(); break;
            case RelayTools.DocSearch:
                properties["repositories"] = new { type = "array", items = new { type = "string" }, minItems = 1, maxItems = 4, uniqueItems = true, description = "Search these authorized repositories together." };
                properties["query"] = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxDocQueryLength, description = "Words to find, read as plain words. Omit to list the repositories with docs you may read." };
                properties["repository"] = DocRepository();
                properties["spec"] = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxDocSpecLength, description = "Only documents of this spec." };
                properties["path"] = DocPath("Only this document.");
                properties["limit"] = new { type = "integer", minimum = 1, maximum = RelayLimits.MaxDocSearchResults, description = $"Most sections; default {RelayLimits.DefaultDocSearchResults}." }; break;
            case RelayTools.DocSection:
                properties["repository"] = DocRepository();
                properties["path"] = DocPath("Document path from a doc_search hit.");
                properties["anchor"] = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxDocAnchorLength, description = "Exact section/excerpt anchor from a hit or nextRead." };
                properties["maxTokens"] = new { type = "integer", minimum = 64, maximum = 2000, @default = 2000, description = "Source-text token budget; prefer 512 and follow nextRead. Reply metadata has its own bound." };
                properties["expectedCommit"] = new { type = "string", minLength = 1, maxLength = 256, pattern = "^[^\\u0000-\\u001F\\u007F-\\u009F]+$", description = "Exact sourceCommit to pin this read; a mismatch returns VersionConflict." }; break;
            case RelayTools.DocSync:
                properties["branch"] = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxDocBranchLength, description = "Branch to follow from now on; default the configured one." }; break;
            case RelayTools.ConnectApp:
                properties["client"] = new { type = "string", @enum = ConnectClients.All }; properties["admin"] = new { type = "boolean" }; break;
            case RelayTools.ControlRequest:
                properties["command"] = new { type = "string", @enum = new[] { "pause", "resume", "stop", "cancel", "register_resource", "revoke_machine", "close_sessions", "appoint_manager", "clear_manager", "preview_close_sessions", "preview_stop" },
                    description = "Before a bulk close or global stop, use preview_close_sessions or preview_stop and show the impact for confirmation." };
                properties["allSessions"] = new { type = "boolean", description = "Use true for preview_stop or for a confirmed global stop. Omit sessionId, actionId and targetSessionId. Running tools are not interrupted." };
                properties["idleMinutes"] = new { type = "integer", minimum = RelayLimits.MinCloseSessionsIdleMinutes, description = "close_sessions: sessions not seen for at least this many minutes." };
                properties["labelPrefix"] = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxIdentifierLength, description = "close_sessions: sessions whose label starts with this, ignoring case; with idleMinutes both must match; alone, chats active in about the last 70 minutes are skipped." };
                properties["targetSessionId"] = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxIdentifierLength, description = "appoint_manager: exact session to add as a manager of this repository; clear_manager: the one manager to remove (omit to remove them all); close_sessions: only this session, instead of the filters." };
                properties["expectedManagerGeneration"] = new { type = "integer", minimum = 0, description = "appoint_manager or clear_manager: required current generation of this repository's managers." };
                properties["humanWords"] = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxManagerHumanWordsLength, description = "Exact single-line human selection attestation, never truncated. Required for appoint_manager or clear_manager, except when a chat adds or removes itself: targetSessionId is its own acting session. Adding or removing any other chat, or all, needs Paul's words." };
                properties["force"] = new { type = "boolean", description = "close_sessions with targetSessionId: close it despite unresolved actions." };
                properties["aliases"] = new { type = "array", items = new { type = "string" } }; Text("reason", "Coordination control explanation."); Text("machineId", "Machine to revoke; required by revoke_machine."); break;
        }
        if (tool is RelayTools.TaskUpdate or RelayTools.TaskClaim or RelayTools.ActionReport or RelayTools.CheckInbox)
            properties["presentStanding"] = new { type = "boolean", description = "Optional: offer one Standing question during direct human interaction; confers no authority." };
        if (tool is RelayTools.ClaimAcquire or RelayTools.ClaimRenew or RelayTools.ClaimRelease)
            properties["filePath"] = new { type = "string", minLength = 1, maxLength = 512, description = "Canonical relative file path from the native adapter's physical proof, instead of resourceId. Requires authenticated protected checkout scope; never supplies machine or root." };
        if (tool == RelayTools.ClaimAcquire)
            properties["confirmGeneration"] = new { type = "integer", minimum = 1, description = "With filePath only: fresh read-only confirmation of this generation and at least 15 seconds of remaining lease; never acquires or renews." };
        return properties;
    }

    private const string SessionOpenRequestId = "Retried with the same arguments, returns the same session.";

    private static string EnvelopeDescription(string field) => field switch
    {
        "repositoryId" => "Authorized repository ID.",
        "sessionId" => "Your session ID.",
        "sessionToken" => "Secret; never share.",
        _ => "Stable request ID; reuse on retry."
    };

    private static object? CompactStanding(string field) => field switch
    {
        "line" => new { type = "object", description = "{id?,text}; to replace a named active line use {replacesId,text,reason}." },
        "grant" => new { type = "object", description = "{id?,scope,targets,expiresAt}" },
        "lines" => new { type = "array", description = "[{id,text}]" },
        "grants" => new { type = "array", description = "[{id,scope,targets,expiresAt}]" },
        "remove" or "approve" => new { type = "array", items = new { type = "string" } },
        "settings" => new { type = "object", description = "{requireResources}" },
        "expectedRevision" => new { type = "integer" },
        _ => null
    };

    private static object StandingIds(string description) =>
        new { type = "array", items = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxStandingIdLength }, maxItems = RelayLimits.MaxStandingLines + RelayLimits.MaxStandingGrants + RelayLimits.MaxStandingProposals, description };

    private static object LineSchema(bool idRequired)
    {
        var properties = new Dictionary<string, object>
        {
            ["id"] = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxStandingIdLength, description = idRequired ? "Line ID." : "Optional line ID; an existing ID proposes an edit." },
            ["text"] = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxStandingLineLength, description = "A settled convention." }
        };
        if (!idRequired)
        {
            properties["replacesId"] = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxStandingIdLength, description = "Active line to replace atomically on approval. Pair with reason." };
            properties["reason"] = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxStandingLineLength, description = "Why the named instruction needs replacement." };
        }
        return new { type = "object", properties, required = idRequired ? new[] { "id", "text" } : ["text"], description = "A standing convention." };
    }

    private static object GrantSchema(bool idRequired) => new
    {
        type = "object",
        properties = new
        {
            id = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxStandingIdLength, description = idRequired ? "Grant ID; name it in authorityRef as grant:<id>." : "Optional grant ID." },
            scope = new { type = "string", @enum = new[] { "repository", "resource", "action" } },
            targets = new { type = "array", items = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxIdentifierLength }, minItems = 1, maxItems = RelayLimits.MaxGrantTargets, description = "Repository, resource IDs or action classes covered; a repository grant defaults to this repository." },
            expiresAt = new { type = "string", format = "date-time", description = "Required future expiry." }
        },
        required = new[] { "scope", "expiresAt" }.Concat(idRequired ? ["id"] : Array.Empty<string>()).ToArray(),
        description = "Typed authority with a scope and an expiry."
    };

    private static object DocPath(string description) => new { type = "string", minLength = 1, maxLength = RelayLimits.MaxDocPathLength, description };

    private static object DocRepository() => new { type = "string", minLength = 1, maxLength = RelayLimits.MaxIdentifierLength, description = "Read this repository's docs instead of repositoryId's; only one you may access." };

    /// <summary>The short field descriptions the forwarding doc tools advertise.</summary>
    private static string CompactDoc(string tool, string field) => field switch
    {
        "query" => "Words to find; omit to list repositories.",
        "repository" => "Another repository's docs; default yours.",
        "spec" => "Only documents of this spec.",
        "path" => tool == RelayTools.DocSection ? "Path from a doc_search hit." : "Only this document.",
        "anchor" => "Exact section/excerpt anchor from a hit or nextRead.",
        _ => "Branch to follow; default the configured one."
    };

    private static object OrderId() => new { type = "string", minLength = 1, maxLength = RelayLimits.MaxStandingIdLength, description = "Standing order ID on this board." };

    private static object AttentionOptOut() => new { type = "boolean", description = "false skips the attention offer on this reply, for work that must not be interrupted." };

    private static object UsageSchema()
    {
        static object Tokens() => new { type = "integer", minimum = 0, maximum = RelayLimits.MaxReportedTokens };
        return new { type = "object", properties = new { inputTokens = Tokens(), outputTokens = Tokens() }, additionalProperties = false, description = "Optional tokens you used since your last report; recorded for measurement only." };
    }

    private static object SourceSchema(bool requirePath = false) => new
    {
        type = "object", additionalProperties = false, required = requirePath ? new[] { "commit", "path" } : new[] { "commit" },
        properties = new
        {
            commit = new { type = "string", pattern = "^[a-fA-F0-9]{40}([a-fA-F0-9]{24})?$" },
            path = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxDocPathLength, description = "Repository-relative Git path." },
            startLine = new { type = "integer", minimum = 1, description = "Requires path." },
            endLine = new { type = "integer", minimum = 1, description = "Inclusive, requires startLine." }
        }
    };

    private static object WorkflowSchema(bool compact = false)
    {
        static object Text(int maximum, string description) => new { type = "string", minLength = 1, maxLength = maximum, description };
        static object OptionalText(int maximum, string description) => new { type = new[] { "string", "null" }, minLength = 1, maxLength = maximum, description };
        object Identifiers(int maximum, string description) => compact ? new { type = "array", items = new { type = "string" } } : (object)new { type = new[] { "array", "null" }, items = new { type = "string", minLength = 1, maxLength = RelayLimits.MaxIdentifierLength }, maxItems = maximum, uniqueItems = true, description };
        return new
        {
            type = "object",
            description = "Optional structured workflow, at most 12288 UTF-8 bytes. Reported evidence only; completed needs every criterion passed with evidence and no unresolved action or restoration. Blocked to ready needs recheckEvidenceRef.",
            properties = new
            {
                state = new { type = "string", @enum = WorkflowStates.All.ToArray() },
                packet = new
                {
                    type = "object",
                    properties = new { goal = Text(2048, "Useful completion goal."), target = Text(2048, "Source, workspace or fixture identity."), authorityRef = Text(2048, "Reference to existing human authority; grants no permission."), restoration = Text(2048, "Expected restoration; actual restoration stays in action reports."), stopCondition = Text(2048, "Condition requiring the participant to stop."), resources = Identifiers(RelayLimits.MaxClaimResources, "Resource IDs this task expects to claim.") },
                    required = new[] { "goal", "target", "authorityRef", "restoration", "stopCondition" }
                },
                criteria = new
                {
                    type = "array", minItems = 1, maxItems = 32,
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            id = Text(128, "Unique criterion ID."), description = Text(2048, "Acceptance criterion."),
                            result = new { type = "string", @enum = CriterionResults.All.ToArray() },
                            evidenceRef = OptionalText(2048, "Nonempty evidence reference required for passed results."),
                            evidenceKind = new { type = "string", @enum = CriterionEvidenceKinds.All, description = "Optional method used to obtain the referenced evidence." },
                            source = SourceSchema(),
                            reportedSupport = new { type = "string", @enum = new[] { "supported", "partial", "unsupported", "unchecked" }, description = "Worker assessment of how well source supports evidenceRef. Separate from Git checks." }
                        },
                        required = new[] { "id", "description", "result" }
                    }
                },
                blockers = new
                {
                    type = "array", maxItems = 16,
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            id = Text(128, "Unique blocker ID."), kind = new { type = "string", @enum = BlockerKinds.All.ToArray() },
                            summary = Text(2048, "Current blocking condition."), recheckCondition = Text(2048, "Evidence needed before clearing the blocker."),
                            options = new { type = "array", minItems = 2, maxItems = 6, uniqueItems = true, items = Text(100, "Plain-text choice."), description = "Optional choices for a human_decision blocker." },
                            recommendedOption = Text(100, "Exact recommended label when options are supplied.")
                        },
                        required = new[] { "id", "kind", "summary", "recheckCondition" }
                    }
                },
                targetSessionId = OptionalText(256, "Optional intended worker session ID; never its private token."),
                reviewAuthorClient = new { type = new[] { "string", "null" }, @enum = new string?[] { "claude", "codex", null }, description = "Optional: the code author's client, recorded as information. Any session may review." },
                reviewCommit = new { type = "string", pattern = "^(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})$", description = "Full Git revision for this review round." },
                reviewBaseCommit = new { type = "string", pattern = "^(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})$", description = "Base commit compared to reviewCommit, preserved on completion." },
                commits = new { type = "array", minItems = 1, maxItems = 32, items = new { type = "string", pattern = "^(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})$" }, description = "Commits produced for this task, including squash revisions when known. Search with task_get section why." },
                rationale = Text(2048, "Why this approach was chosen, including alternatives considered."),
                reportedOutcome = new { type = "string", @enum = TaskOutcomeCodes.Outcomes, description = "Worker report only. Completed permits completed or already_satisfied, blocked permits correctly_stopped, requires_clarification or failed. Partial and incorrect_completion require ready or blocked." },
                changeSet = new { type = "object", additionalProperties = false, description = "Optional live local branch and fixed baseline for file overlap checks.",
                    required = new[] { "baseCommit", "branch" }, properties = new { baseCommit = Text(64, "Full base commit SHA."), branch = Text(200, "Local branch name.") } },
                priority = new { type = new[] { "integer", "null" }, minimum = -1000, maximum = 1000, description = "Higher is offered first." },
                recheckEvidenceRef = OptionalText(2048, "Nonempty reference required when explicitly changing blocked to ready."),
                dependsOn = Identifiers(RelayLimits.MaxDependencies, "Task IDs on this board that must be completed before this task is offered.")
            },
            required = new[] { "state", "packet", "criteria", "blockers" }
        };
    }
}
