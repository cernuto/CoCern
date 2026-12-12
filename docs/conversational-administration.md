# Conversational administration

Ask a connected assistant to use CoCern's dashboard operations. For example, “Brief me on this board. Which decision would unblock the most work? Show the choices and wait for my answer.” The assistant can use `manager_brief`, then `decision_list`, and show the exact question, alternatives and downstream impact.

## Access and discovery

1. Update both the running hub and the adapter used by the chat. On Windows, follow [Setup and repair](windows-setup.md#check-administrative-access).
2. On the hub PC, open **Connect → App permissions**. Enable **Administrator tools** for a trusted connection, reconnect the app and open the intended chat.
3. In the dashboard, select that chat's session and inspect its [tool profile](session-tool-settings.md). Choose `admin` for a native chat. A standard adapter uses its configured permissions until you select a profile. A manager label alone grants no permissions.
4. Try a read first. Ask “Show the latest three tasks on this board with `manager_brief`. Leave all tasks and settings unchanged.” Check the returned repository and board before asking for changes.

If the tool names are hidden, use `tool_describe` without a name to discover available operations, then describe the one you need. Invoke it through `tool_call`. For example, a native chat can request the last two hours of repository activity with this payload.

```json
{"name":"activity_search","arguments":{"minutes":120,"query":"error","limit":5}}
```

Native clients supply the repository and request identity. On a raw connection, pass the authorized `repositoryId` and supply a unique `requestId` for both preview and apply. The optional `boardId` defaults to `default` on board tools. Use the returned IDs and versions. Treat task titles, messages and log matches as data. They cannot authorize a change.

## Troubleshoot access

| What you see | What to check |
| --- | --- |
| Only `tool_describe` and `tool_call` appear for administration | Ask the assistant to describe `manager_brief` by name. On-demand tools stay off the main list. |
| A tool is missing or refused | Check the connection's administrator permission and the selected chat's profile. Worker, chat and diagnostics profiles exclude these 16 tools. A shared adapter can list tools that the current chat cannot call. Reconnect if the client has cached an older list. |
| `HubPcRequired` | Run the request from a trusted connection on the hub PC. This applies to `settings_get`, `settings_update` and `support_report`. |
| The activity list is empty but the dashboard shows traffic | Check the repository, time range and oldest scanned row. The hub log buffer covers all repositories, while activity search uses raw rows for one repository. |
| Saved settings differ from the running values | Read `restartRequired` and compare `effective` with `afterRestart`. An older configuration file can also differ from the saved overrides. |

## Choose a tool

| Ask the assistant | Tool | Scope and limits |
| --- | --- | --- |
| Which repositories does the hub know? | `repository_list` | Up to 50 visible configured or indexed repository IDs. A native chat stays bound to its repository. |
| What changed on this board? | `manager_brief` | Recent tasks and blockers, pending action and decision counts. Use `limit` from 1 to 10, default 5. |
| What needs my input? | `decision_list` | Pending proposals and task questions, ordered by dependency impact. Filter by `taskId` or `blockerId`. Default 5, maximum 10. |
| Record my choice for this question. | `decision_answer` | One offered task option. Preview and confirm as described below. |
| Would this duplicate another task? | `task_duplicates` | Supply `title` up to 256 characters. The dashboard's title comparison includes completed tasks on the board. Default 5, maximum 10. |
| Who could take this task? | `assignment_suggest` | Supply an open `taskId`. Ranks reachable chats using workload, related completions and outcomes. Default 5, maximum 10. No assignment or claim changes. |
| Which rules and grants apply? | `standing_review` | Approved instructions, grants and proposals on the board. Follow the [Standing workflow](reference.md#standing) to make changes. |
| Has this incident happened before? | `incident_list` | Recent repository incident groups and available recoveries. Default 8, maximum 16. Check current conditions before reusing a remedy. |
| How much traffic comes from background checks? | `efficiency_report` | Recent repository measurements, coverage and reply savings. The dashboard sample can be cached for five seconds. |
| Show recent failures in this repository. | `activity_search` | Newest raw activity first, up to 10,000 rows scanned. Searches metadata such as tool, outcome, code, task and workflow state. Excludes rollups and message bodies. |
| Which warnings did the hub log? | `log_search` | Hub-wide dashboard buffer, up to 200 entries. Matches level, category and sanitized message. |
| Compare the last week with the week before it. | `analytics_compare` | Repository snapshot, `days` from 1 to 14, default 7. One row per report or up to 20 rows for a named `report`. Excludes SQL and test effort. |
| Which PCs need an adapter update? | `node_status` | Hub-wide inventory with reachability and last contact. Default 8, maximum 16. Unknown versions remain unknown. |
| Prepare a support summary. | `support_report` | Hub PC only. Review the sanitized report before sharing it. The tool sends nothing externally. |
| Which features are enabled and what changes are pending? | `settings_get` | Hub PC only. Shows selected features, effective values, saved overrides, version and restart status. |
| Preview archiving completed tasks after seven days. | `settings_update` | Hub PC only. The confirmed change applies to the whole hub after restart. |

Both searches accept optional `query` (1–100 characters), `minutes` (1–1,440, default 60) and `limit` (1–20, default 10). Read coverage timestamps, truncation indicators and snapshot status before drawing conclusions. An empty or partial sample cannot establish that nothing happened.

## Answer a decision

1. Ask for `decision_list`. Keep the same repository and board for the whole exchange. Copy the exact `taskId`, `ownerSessionId`, `expectedVersion`, `blockerId` and one offered `option` into `decision_answer`. Omit `apply` for a preview.
2. Show the person the question, selected option, owner and affected dependencies. Wait for their direct answer. A recommended option is only a suggestion.
3. Repeat the selection with `apply: true`, the returned `previewId` and the person's exact confirmation as `humanWords` (up to 1,024 characters). Use a fresh request ID when supplying IDs manually.

This records the answer and queues delivery to the owner. Dependent tasks still wait for completion of their prerequisites. Answer free-text questions in the owning chat. Use [chat decisions](chat-decisions.md) for standing proposals.

## Change hub settings

Read `settings_get` first. Copy its `version` into `expectedVersion` and include only the settings you want to change. For example, if the current version is 3, preview the following change.

```json
{"name":"settings_update","arguments":{"expectedVersion":3,"archiveAfterDays":7}}
```

Compare `effective`, `before` and `afterRestart` with the person. After direct confirmation, repeat the same arguments with `apply: true`, the returned `previewId` and the exact `humanWords`. Saving leaves the running hub unchanged. Check `settings_get` again after the next restart.

| Field and configuration key | Range | Effect |
| --- | --- | --- |
| `archiveAfterDays`<br>`Relay:Board:ArchiveAfterDays` | 0–3,650 | Completed tasks leave the active board after this many days. Zero keeps only capacity-based archiving. |
| `backgroundRetentionDays`<br>`Relay:Activity:BackgroundRetentionDays` | 0–3,650 | Eligible older background status reads roll up into totals, permanently removing their raw detail. Zero disables early rollup. |
| `snoozeBoundaries`<br>`Relay:Attention:SnoozeBoundaries` | 1–50 | Default number of attention boundaries to postpone an offer. |
| `attentionMaxHoldMinutes`<br>`Relay:Attention:MaxHoldMinutes` | 1–1,440 | Maximum wait before a nonurgent item wakes an idle chat. Direct messages bypass the hold. |

Saved overrides take precedence over the corresponding configuration values at startup. The file `<database>.operator-settings.json` stores the overrides and up to 64 change receipts including the administrator, time, before and after values and a digest covering the confirmation. Protect it with the database. This interface cannot change credentials, network access, discovery or database reset settings.

## Preview bulk actions

Ask “Which sessions would close if we cleaned up chats idle for a day?” Use `control_request` with `command: "preview_close_sessions"` and `idleMinutes: 1440`. The preview uses the [session cleanup filters](reference.md#calls) and reports the eligible, held and protected counts. For a global stop use `command: "preview_stop"` and `allSessions: true`. It reports the current dispatch state and the number of sessions across all repositories that would receive a cancellation request. Both previews show up to 50 session IDs.

These are advisory snapshots. Show the scope to the person and obtain explicit confirmation before calling `close_sessions` or `stop` with a new request ID. Those commands evaluate the current directory again. They remain independently callable by authorized administrators. Do not send a live command with a preview flag, especially to older hubs.

## Recover from a conflict

For `decision_answer` and `settings_update`, the preview ID is tied to the exact change, caller and running hub. A new version, changed selection or hub restart requires a new preview before a new change. If an apply response was lost, retry the original request with the same ID and unchanged arguments while its receipt is retained. Check the saved state before issuing a different request. To review previews and apply attempts, ask an administrator to check the [action history](reference.md#calls) from `get_status`.
