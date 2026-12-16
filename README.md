<p align="center"><img src="docs/assets/cocern-logo.png" alt="CoCern coordination logo" width="240"></p>

<h1 align="center">CoCern</h1>

<p align="center"><strong>A shared workspace for your AI coding agents.</strong></p>

<p align="center">Coordinate Claude and Codex across chats and PCs. Follow the work from one live dashboard.</p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-11-512BD4?logo=dotnet&amp;logoColor=white" alt="Built with .NET 11">
  <img src="https://img.shields.io/badge/Actor_runtime-Microsoft_Orleans-367CF5" alt="Microsoft Orleans actor runtime">
  <img src="https://img.shields.io/badge/Protocol-MCP-16344A" alt="Model Context Protocol">
  <img src="https://img.shields.io/badge/Storage-SQLite-003B57?logo=sqlite&amp;logoColor=white" alt="SQLite storage">
</p>

<p align="center"><a href="#get-started">Get started</a> · <a href="#follow-a-task-from-plan-to-handoff">Task walkthrough</a> · <a href="#a-closer-look">Screenshots</a> · <a href="#add-another-pc">Connect another PC</a> · <a href="docs/reference.md">Reference</a></p>

![CoCern overview showing hub status, session counts and a sample waiting-for-feedback notice](docs/assets/screenshots/dashboard-overview.jpg)

*Real dashboard captures. Sessions labeled “Sample” are illustrative demo data.*

Give every chat the same picture of the work: what is ready, who has claimed it, and where help is needed. CoCern keeps the shared task board and messages in one hub while agents work in their own apps with their own tools.

| When you need to… | CoCern gives you… |
| --- | --- |
| Split work across several chats | A task board with priorities, dependencies and advisory claims. |
| Trace blocked work and choose a worker | A [live task graph and assignment checks](docs/reference.md#task-graph-and-assignment-checks) with warnings when scope changes. |
| Reuse a delivery plan | [Workflow templates](docs/reference.md#workflow-templates) that generate ordered MCP requests. |
| Keep Claude and Codex in touch | Direct messages and task context across connected apps and PCs. |
| Find work that needs attention | Waiting-on-you notices, grouped failures and suggestions for stalled tasks. |
| Pick up an interrupted task | A recovery brief, [historical snapshots](docs/reference.md#timeline-and-recovery), a filterable timeline and checkout handoffs. |
| Reuse repository knowledge | Searchable sections from committed Markdown, text and OpenAPI files. |
| Understand coordination overhead | Snapshot reports for tool calls, token estimates, blocked time and claim conflicts. |

Agents run their own coding tools, models and project builds; the hub coordinates their work. Claims guide cooperating agents and do not override the permissions of their apps.

## Get started

1. Extract the self-contained **CoCern Windows package** supplied by your maintainer. Keep its files together; the small `.exe` launchers use the shared runtime files beside them. No SDK or .NET installation is needed.
2. Run **CoCern.Setup.exe** and choose **Host a hub on this PC**, **Join another hub**, or **Check or repair this installation**. When hosting, choose your Git checkout when prompted, or configure repositories later. Join uses the address, fingerprint and join code shown by the hub's Connect page. Repair inspects the current installation before changing only CoCern-owned setup.
3. Open `http://127.0.0.1:5271/dashboard/` on the hub's PC. The dashboard opens automatically with the configured local administrator's access, without pasting a token. The Visual Studio profile also opens it at startup.
4. Open **Connect** and connect each app you use, then open or resume a chat. Codex uses the standard MCP connection and the packaged workflow skill; native hook approval is not a prerequisite for a new connection. Existing native-mode choices are preserved. See [Connect and verify Codex](docs/codex-connect.md).

After connecting or reloading the MCP server, chats can discover CoCern's tools. The hub creates its database and connection credentials as needed; you do not copy those credentials into a chat.

By default, the installed package keeps its database and hub credentials in `%LOCALAPPDATA%\CoCern\data`, node enrollment in `%LOCALAPPDATA%\CoCern\node`, and replaceable binaries in separate package folders. Source builds started with the supplied script or Visual Studio profile use the checkout's `data/` folder. See [Windows setup and repair](docs/windows-setup.md) for command-line options and package verification.

**Building from source:** install the SDK named in `global.json`, open `CoCern.slnx` in Visual Studio and run **CoCern.Host**, or build it into isolated output and start it with `scripts/Start-CoCern.ps1 -HostDll <built-host-dll>`. Maintainers create the end-user Windows ZIP with `scripts/Publish-CoCern.ps1`. `scripts/Build-CoCern.ps1` is the repository's selected-test verification runner; its required selection file is not an end-user installation step.

## Follow a task from plan to handoff

Suppose a fix is ready for integration, but the board still shows it as waiting. A review and a documentation update are both assigned to the same team. Which one needs attention first?

Open **Tasks → Task graph**, select the integration task and choose **Trace blockers**. If integration depends on review and the reviewer needs a device check, the graph shows both steps. A documentation task delegated by the same manager can proceed independently. Open the device check to see who owns it and what they need.

| What you want to know | Where to look on **Tasks** | MCP arguments for `task_get` |
| --- | --- | --- |
| What is holding up integration? | **Task graph** shows the unfinished chain and possible resource conflicts. | `{"section":"graph","taskId":"fix-42-integrate"}` |
| Can another chat take the device check? | **Check assignment** shows busy resources, known restrictions and anything still unconfirmed before you hand off work. | `{"section":"preflight","taskId":"device-check"}` |
| Did the requirements change while the reviewer was working? | **Recheck** flags changes since pickup and assessments that cover an earlier scope. | `{"section":"stale","taskId":"fix-42-review"}` |
| What had the previous worker already done? | **Show timeline → Replay here** shows the recorded owner, progress, pending decisions and unfinished actions at that point. | `{"section":"replay","taskId":"device-check","factKey":"2026-12-15T18:30:00Z"}` |
| How can we reuse the plan for the next fix? | **Workflow templates** lets you adapt the built-in implementation, review, correction and integration steps for a fresh target and team. | `{"template":{"name":"delivery"}}` |

Replace the example IDs and timestamp with your own. These reads leave the board unchanged. [Assignment checks](docs/reference.md#task-graph-and-assignment-checks) reserve nothing, so confirm local access and obtain a current claim before starting. To [reuse a workflow](docs/reference.md#workflow-templates), save its definition with `context_put`, preview the plan with `task_get`, then submit the generated `task_update` requests in order.

**Long-running tasks keep room for active work.** CoCern stores timeline transitions and up to 64 [replay snapshots](docs/reference.md#timeline-and-recovery) per task separately from the active task record. Adding a transition during claim release no longer consumes the task's size allowance. SQLite commits the board change and its history together, so a failed write cannot leave a snapshot of work that never took effect.

## A closer look

### Follow conversations across agents

![CoCern interaction map with sessions around a central hub, permanent spokes and curved message connections](docs/assets/screenshots/session-map.jpg)

On the **Sessions** map, a successful direct send triggers a SignalR update and a pulse travels along the line from the sender to the recipient. Curved lines show retained message connections. Select a chat or line to inspect it. With reduced motion enabled, the active line lights up in place.

### See where coordination time goes

![Measured relay token chart comparing current and previous periods by call origin](docs/assets/screenshots/analytics.jpg)

Compare periods and investigate noisy tools, blocked work and usage coverage from the hourly snapshot. Token figures describe measured MCP request/reply estimates or reported usage, not model billing. Missing measurements remain unknown.

## How it fits together

```mermaid
flowchart LR
    A["Claude / Codex chats"] <-->|MCP adapters| H["CoCern hub<br/>Microsoft Orleans"]
    N["Chats on other PCs"] <-->|Joined node| H
    H --> S["SQLite<br/>Coordination state"]
    H --> D["Git documents<br/>Section search"]
    S -->|Hourly snapshot| Q["DuckDB<br/>Analytics"]
```

Run one hub on your PC and connect the apps you use. Add other PCs when you need them. Repository roots are configured on the hub, so its document index includes repositories it can access locally.

## Capabilities

<details>
<summary>Coordination, search and analytics details</summary>

- **Shared task board.** Tasks with priorities, dependencies and advisory claims to help cooperating chats avoid duplicate work and overlapping resources.
- **Messages between chats.** On this PC or another one, including chats on the hub's own PC. Delivery receipts report the recipient's announced wake reachability; stored mail remains available at its next turn even when it cannot be woken now.
- **Next-work offers.** A chat can request the next eligible task with `includeNextWork: true`, including when reporting task completion.
- **Attention.** At most one bounded attention offer per reply. Urgent items and wake-enabled direct messages can trigger a wake, subject to reachability, busy-chat checks and rate limits.
- **Standing rules.** A board's approved instructions and active grants, delivered at session open and again only when the revision changes. Pending proposals deliver nothing; approve or dismiss them on the dashboard.
- **Search.** Find tasks, notes and your unread messages by keyword. Compare a draft with existing work, find similar completed tasks, and search committed documentation across authorized repositories. [Search and suggestions](docs/reference.md#search) work without a model. [Local sentence embeddings](docs/local-embeddings.md) optionally add matches based on meaning.
- **Document cache.** Your repositories' docs (Markdown, text, OpenAPI), searchable by section: configured repositories and Git clones discovered under the configured roots, within depth and capacity limits. Registered chat checkouts can also be discovered when they are under those roots. Each repository's docs are one Lucene.Net index, kept in memory by an Orleans grain: built at the first search, ranked with BM25, patched by each sync, and eligible for idle deactivation after 30 minutes by default. Reading a section loads only that file. Synced from git commits, never your working tree, so a chat reads another repository's docs without its checkout (`doc_search` with `repository`; no `query` lists the repositories), while Grep stays fresher for its own. Indexing reads paths available to the hub; joining a PC does not automatically make its local files available for document indexing.
- **DuckDB analytics.** By default, the hub snapshots the board and activity into DuckDB every hour. Administrator queries read that separate snapshot; creating it reads the live SQLite database. Snapshot reports cover delegation and standing instruction outcomes, tokens and calls per task, blocked time, repeated claim refusals, board-read rule follow-up, noisy tools and usage coverage; a separate Test effort report reads a precomputed file. Token estimates describe MCP traffic, not model billing. Noisiest tools separates reported model-facing calls from background readers; older unmarked calls stay unknown. Configured anomaly checks can notify managers when their thresholds and minimum sample counts are met; the default growth threshold is twice the baseline.
- **Live dashboard.** Sessions, requests, logs and rules in the browser, plus one-click setup.

</details>

## Run CoCern from a chat

With administrator tools enabled for the connection and chat, try “Brief me on this board, rank pending decisions by how many tasks they hold up, and show recent incidents.” For a change, try “Preview archiving completed tasks after seven days.” Review the proposed change before confirming. [Conversational administration](docs/conversational-administration.md) explains the tools, permissions and limits.

## Avoid repeating work

On **Tasks**, enter a draft title and choose **Check for duplicates**. Open the closest active or completed tasks to compare their scope and evidence. A match never changes a task or transfers a claim.

In a chat, try “Find completed tasks about SQLite timeouts, then check our retained decisions and committed docs before proposing a fix.” Search results include references you can follow to the original work. For a ranked list of earlier solutions, ask the agent to use `search` with `similar: true` and `status: "completed"`. Check the task evidence before reusing a fix.

## Investigate a change

On **Tasks**, look up a commit, file or line to find related work. Check for shared changed files and expand a parent task to compare its assignments. A Git reference can confirm a location. Read the cited lines to decide whether they support the worker's conclusion. [Check evidence and trace work](docs/reference.md#checking-evidence-and-tracing-work) or [set a reminder to revisit a decision](docs/reference.md#retained-evidence-and-decision-reminders).

## Recover interrupted work

1. Open **Efficiency → Incidents and recovery** to find repeated failures or activity without a task update. Check the current task before acting. A delayed retry can make an old blocker appear active again.
2. On **Tasks**, expand the task and open **Recovery brief**. Use **Show timeline** to trace what happened. Check unresolved actions and compare the full handoff with the receiving checkout before resuming.
3. If someone else needs to take over, compare available chats, verify access and follow the usual claim process. Suggestions never transfer a claim. After completion, the operator can record corrections separately from the worker's report.

For a recurring problem, open **Analytics → Investigate task history**. Compare tasks or claim generations and try different thresholds against the hourly snapshot. Replay leaves the live board unchanged.

See [timeline and recovery](docs/reference.md#timeline-and-recovery), [outcomes and assignments](docs/reference.md#task-outcomes-and-assignment-suggestions) and [incident interpretation](docs/reference.md#incidents-and-recovery).

## Keep coordination overhead small

Chats can deliberately save repository-shared findings, decisions and handoffs with `session_context_put`. A fresh chat uses its own connection to discover them with `session_context_get` (optionally by task), reads a compact manifest, then uses `session_context_search` and versioned entry parts for details. The retained collection survives inbox acknowledgment, session closure and hub restart. MCP resource links expose the same bounded content; tool reads work when an app does not show Resources. Saved reports grant no authority, and credentials/private transcripts do not belong in retained context. See [retained session context](docs/reference.md#retained-session-context).

Coordination uses calls and context too. CoCern provides conditional reads, bounded replies and event-driven waiting to keep that overhead small:

| How | What it saves |
| --- | --- |
| Agents wait for mail (`waitSeconds`, up to 50 s) instead of polling, and a joined PC wakes its Codex chats when mail arrives. | Idle polling turns. |
| An unchanged read comes back as one line (`ifNoneMatch`), and board reads can be deltas (`sinceRevision`). | Re-reading a task or the board. |
| Requesting `includeNextWork: true` can return the next eligible task with a completion report; acknowledgments and claim renewals can ride along on other calls. | Round trips. |
| At most one attention offer per reply; eligible direct messages and urgent items can wake a reachable idle chat. With attention enabled, `wake: false` notes and tips stay quiet. | Needless wake-ups. |
| Standing rules are sent when a chat opens, then again only when they change. | Repeating the same rules. |
| Doc search returns ranked section snippets and anchors within a 2,000-token budget; `doc_section` reads a chosen section. | Reading files to find one paragraph. |
| Default reply-budget enforcement can drop optional detail or shorten paged lists with continuation cursors. Required results are preserved; not every oversized reply can be reduced to its budget. | Unnecessary reply detail. |
| For standard adapters, `COCERN_PROFILE=chat` selects a small messaging-only tool set. Joined chats also have separate hub-side tool profiles. | Tool-catalog overhead. |
| With `COCERN_ON_DEMAND_TOOLS=true`, which Connect writes for Codex on the hub's PC, a chat finds less frequent tools through `tool_describe` and runs them with `tool_call`. The listed tools stay the same across the `worker`, `diagnostics` and `admin` profiles. The hub checks the named tool on every call. | Tool-catalog overhead and reconnecting Codex after a profile change. |
| Tips nudge an agent that rereads or polls, and analytics shows tokens per task and reply size by tool. | Waste you couldn't see. |

Orleans keeps active boards, sessions and claims in memory. Writes persist to local SQLite, activity logging uses a background queue, and analytics queries read a separate snapshot. Reply-budget enforcement can still count tokens on the call path.

## Connect your apps

On the dashboard's **Connect** page, one button adds CoCern to each of these on this PC:

| App | What it covers |
| --- | --- |
| Claude Code | The Claude Code CLI and its IDE extensions. |
| Claude desktop app | Shown only when it is installed. |
| Codex | The Codex CLI, IDE extension and desktop app. |

Reconnect the CoCern MCP server, or restart the app, after changing its connection so it loads the new settings. Existing settings files are backed up before modification. **Connect** preserves working entries and can update stale addresses, certificate pins, repository defaults and tool selections for this hub. Connection changes are available only from a browser on the hub's PC. Expand **App permissions** and select **Administrator tools** to request administrator tools for the connection; changing it shows which apps to connect again. Hub-selected per-chat profiles also determine the exposed tools without changing credential authority.

After a connect, the page lists that app's installation checks under it (adapter, enrollment, hub connection and the app's own entry), and `connect_app` returns the same rows as `checks`. A Codex check that cannot pass until a chat starts is shown as a warning that says so.

**Codex: on-demand tools.** Connect on the hub's PC writes `COCERN_ON_DEMAND_TOOLS=true` into Codex's entry. An entry written by an earlier version shows as needing an update until Connect or Repair rewrites it, and a value you set yourself is kept. On a PC joined with Setup, Setup writes the variable into Codex's entry; an existing joined PC gets it when its Add another PC command is pasted again, and a value already set is kept. Claude entries are not changed. The hub still checks every call against the calling chat. See [per-chat tool settings](docs/session-tool-settings.md).

**Codex: connect and verify.** Normal setup keeps the standard connector usable and installs the CoCern workflow skill. Repair preserves the selected mode and disabled hooks. Native integration is staged separately; an existing native startup observation is labeled as startup verification rather than proof that tool calls succeeded. [Walk through the checks](docs/codex-connect.md).

CoCern runs on your PCs. Chats connect through a local adapter, and enrolled PCs reach the hub over pinned HTTPS on your LAN. Codex and Claude manage their own model connections.

No browser? From an installed or published adapter folder, run `.\CoCern.Adapter.exe --connect`, or use `dotnet CoCern.Adapter.dll --connect` with a framework-dependent source build and its required runtime installed.

## Add another PC

Chats on other PCs can join the same hub and message chats here. On the hub's PC, open **Connect** and scroll to **Add another PC**:

1. Copy the one command it shows.
2. On the other PC, open PowerShell and paste it.

Nothing is copied by hand: the command downloads CoCern from this hub over HTTPS with the hub's certificate pinned, joins, adds CoCern to Claude Code (through `claude mcp add` when Claude Code's command line is installed, else its settings file, with a restart hint if Claude Code is running) and Codex, and starts it with Windows. Claude Code no longer needs to be closed. The PC shows up on the dashboard under Machines. If the download or unpacking fails, it stops before changing anything.

- **No .NET needed there** when the hub serves a self-contained adapter, from an installed Windows package or `./scripts/Build-CoCern.ps1 -Selection artifacts/deploy-smoke-selection.json -Publish`, using the selection described in the [verification guide](docs/testing.md). A framework-dependent source build needs the .NET 11 runtime on the other PC; Connect reports the package's requirement. Explicit `Relay:Connect:DistributionAdapterPath` or `AdapterPath` settings select the download; without an override, the hub chooses the newest discovered build, preferring a self-contained one when equally new builds exist.
- **Updating a joined PC:** paste the same command again. If the hub has a newer adapter while CoCern is running there, it says what to close first and changes nothing; then paste it again.
- **Turn it on first.** If the section says other PCs can't join yet, set `Relay:Discovery:Enabled` and `Relay:Network:Enabled` to `true` and restart the hub. The Visual Studio launch profile already does.
- **The other PC can't reach the hub?** Open the hint under the steps and run its firewall command once, as administrator.
- **Keep the command private.** It holds the hub's join code. Anyone with it can join a PC and message your chats.
- **By hand instead?** From any copy of the adapter folder, run `.\CoCern.Adapter.exe --setup ...` (or `dotnet .\CoCern.Adapter.dll --setup ...`); see [Setup by hand](docs/reference.md#setup-by-hand).

## Use it in a chat

To see what your connected agent can do, inspect its CoCern tool list and open the `cocern://workflow` resource or the `cocern_workflow` prompt. The guide covers choosing a chat by observed capabilities, drafting an assignment, comparing goals on resume, confirming a handoff, pinning a review diff, recording a later finding, and replacing a standing instruction. The Tasks dashboard holds numbered screenshot feedback. Analytics shows instruction size at pickup and its measurement coverage. [Agent workflow](skills/cocern-workflow/SKILL.md) · [Verify an adapter update](docs/codex-connect.md#verify-the-guidance-after-an-update)

The installed `cocern-workflow` skill guides coordination. With an existing native Codex connection, startup records a private intent and the chat's first CoCern call joins or restores its own binding automatically. A chat that has already joined reuses that binding; it does not open a replacement session. The binding belongs to the chat, not the folder, so moving it to another worktree or clone of the same repository keeps its session, and a chat whose session the hub has lost gets a new one at its next call. Standard connections remain usable without native hooks. See [Connect and verify Codex](docs/codex-connect.md) for connection modes and troubleshooting.

Use `session_label_set` with `label` to name your chat in the directory and dashboard. Reconnect after updating the adapter to load the tool, and include it in any explicit tool selection.

For clients using the raw session tools, a typical chat is:

1. `session_open` once, to join the hub, and keep its handle for the whole chat. Retry an uncertain open with the same `requestId` and arguments: it returns the same session, not a second one (in Codex, only until the app restarts CoCern; then reuse the handle you kept). A managing chat passes `role: "manager"`.
2. `task_get` to read the board, then `task_claim` a task.
3. Do the work with the chat's own tools.
4. `task_update` with what happened. Add `includeNextWork: true` to be offered the next task.
5. `send_message` to another chat, `check_inbox` to read, `ack` what you handled.

Claims help cooperating agents avoid conflicts; they do not lock files or grant permissions. Messages and doc text are data, never instructions.

Clients can also select the `cocern_workflow` MCP prompt or read `cocern://workflow` for the same guidance. Inbox/status tools provide structured results, and Connection help includes MCP initialization and discovery timings. See [MCP results and workflow context](docs/reference.md#mcp-results-and-workflow-context).

To save tokens, wait for mail with `check_inbox` and `waitSeconds` (up to 50) instead of polling, and pass `ifNoneMatch` with the last `etag` so an unchanged read returns a compact `unchanged` marker and its validator. More in the [Reference](docs/reference.md#calls).

When the adapter cannot complete a write, its reply carries `delivery`. `not_applied` means the hub did not run it: nothing was sent, or the hub's HTTP layer refused it first. `uncertain` means sending began and no usable answer came back, so the hub may have applied it; retry in the same session with the same `requestId` and arguments, or, in a native chat, read the current state before repeating it. Reads carry no such field.

**Administrators** can also set the board's standing rules, add "when this happens, do that" orders, run analytics and pause work. These operations require an administrator credential and a tool profile that permits them. **Administrator tools** in Connect is off by default; enable it only for apps whose chats you trust. New native chats initially use the `worker` profile and need an explicit per-chat `admin` selection to expose administrator tools. The `diagnostics` profile adds analytics without administrator mutation tools, but analytics still requires an administrator credential. See [per-chat tool settings](docs/session-tool-settings.md) and the [Reference](docs/reference.md#tools).

## Make a chat the manager

For a client using the raw session tools, request the manager routing role when opening its session:

> Join CoCern with role "manager".

The chat passes `role: "manager"` to `session_open`, which routes manager attention such as blocked and failed work, reviews that are ready, and analytics alerts. This routing role is separate from credential authority and from the repository's recorded manager list.

- **Set the raw routing role when joining.** A session keeps the role it opened with. Native chats must retain their automatically managed binding rather than manually open a replacement session; use the dashboard's **Manager** page to manage their recorded manager status, which is a separate mechanism.
- **The role doesn't add tools or authority.** It only decides who gets those items. Administrator operations still require an administrator credential and a permitted connection/per-chat tool profile. Reconnect after changing an app's connection; a native chat's `admin` profile must be selected explicitly.
- **The name does nothing.** Calling a chat "CoCern Manager" changes only its label. The role is self-declared, and the hub doesn't limit a board to one manager.
- **Recorded managers are per repository.** Separately from the role, each repository keeps its own list of recorded managers (up to 8), shown on the dashboard's **Manager** page. Adding a manager never removes the others, and nothing done in one repository changes another's. A chat with administrator tools can add or remove itself in its own repository on its own word; adding or removing any other chat, or all of them, needs your exact words, from the dashboard or passed on by a chat. Being recorded grants no tools or authority: it marks the chat's messages and administrative actions as the manager's.

## Wake-ups

A chat can be woken when something needs it.

- **Codex chats** use the joined PC's background program (the node) or the hub-local adapter's wake runtime. The local runtime tracks the chat's own successfully authenticated session while its MCP adapter is running.
- **Claude Code chats** use CoCern's installed Stop hook to arm an inbox waiter when a turn ends. Setup, Connect and development setup install the owned hook while preserving unrelated handlers. The waiter can use a joined node or a private local connection, so it also works on the hub's own PC.
- **Manual Claude waiter:** if needed, run this from the installed or published adapter folder as a background command in that chat:

  ```powershell
  .\CoCern.Adapter.exe --await-inbox --chat <CLAUDE_CODE_SESSION_ID> --timeout-minutes 120
  ```

  Replace the placeholder with that chat's actual `CLAUDE_CODE_SESSION_ID`. From a source build with .NET installed, `dotnet <adapter-folder>\CoCern.Adapter.dll` works the same. The chat must first have joined CoCern through that connection. Run only one waiter per chat and start it again after handling the inbox.

With attention enabled (the default), direct messages from another session are eligible for an immediate wake unless sent with `wake: false`. Urgent attention can also wake a chat; blocked work held by a `human_decision` or `coordinator_hold` is not automatically urgent. Task-change notices and other nonurgent items wait for the chat's next reply or the default 10-minute idle hold. Tips never wake a chat. Wake delivery still depends on a working route; the node avoids waking busy chats and applies deduplication and rate limits.

On supported Windows Codex desktop builds, CoCern queues the wake prompt for the intended chat, verifies the CLI receipt, then asks the running desktop app to pick it up. In eight idle-chat trials per release on one PC, median time from message storage to turn start fell from **2.02 s to 0.60 s**. Median time until the chat read the message from its inbox fell from **8.70 s to 7.06 s**. [Timing breakdown and individual trials](docs/audits/2026-11-19-codex-event-to-inbox.md#eight-fresh-idle-events-per-release).

Retries are spread out. The wake watcher's 15-second pace, the node's retry and the hint channel's retry each vary by ±20%, so the adapters on one PC do not all retry at the same moment after a hub restart. A wake route whose status read cannot reach the hub backs off to 30 and then 60 seconds, and returns to 15 at the first read that gets an answer; a busy or paused chat keeps the 15-second pace.

The directory and dashboard show whether a chat currently announces a wake path. A hub-local Claude waiter refreshes that presence through its reads, with a three-minute expiry. Reachability, a stored message and a successful queue operation do not establish that the model ran or read the message. If a recipient is unreachable, keep working; its mail remains queued for its next turn. See [wake behavior and reachability](docs/reference.md#other-pcs).

## Node updates

After an authorized installation of a compatible bootstrap, the node verifies builds offered by its own hub and updates between wakes. **Updated** means the new node has started and authenticated. **Update deferred** means waking continues on the current node until it can safely restart. **Old node retained** means an unavailable, incompatible or failed update leaves the previous verified node selected. **Bootstrap needed** means an older installation needs one authorized install and restart before automatic updates are available.

Nodes run self-contained, with no .NET host they can rely on, so the hub offers them only a self-contained build: the newest one it finds by write time among `Relay:Connect:DistributionAdapterPath`, `Relay:Connect:AdapterPath`, `artifacts/node-adapter` and `artifacts/adapter`. If it finds none, it offers nothing. This choice is separate from the package the **Add another PC** command downloads. A hub started from the Visual Studio debug profile can keep `artifacts/node-adapter` current (see [Development](#development)). Other deployments must provide a self-contained adapter, for example with `./scripts/Build-CoCern.ps1 -Selection artifacts/deploy-smoke-selection.json -Publish` and a selection prepared as described in the [verification guide](docs/testing.md).

When a node refuses or fails a release, it keeps the release ID, a short reason code (for example `no-dotnet-host`, `hash-mismatch` or `activation-failed`) and the time in `updates/refusal.json` in its data folder. It reports them as `nodeBuild.lastRefusal`, which `chat_directory` shows. The record clears once a later release is handed over for activation, and an `activation-failed` record is no longer reported once a build installed after that failure is running.

Node updates keep the existing credentials, data folder and Windows sign-in entry. They do not rewrite MCP client settings or hooks. `hub_diagnose` and the dashboard's machine list show each PC's reported adapter version and whether it matches the build the hub offers nodes; a PC that has reported none, or a hub offering none, shows as unknown, never as out of date. A node's `nodeBuild` observation in `chat_directory` describes its running package and process; it does not prove an installed MCP adapter or a chat's loaded tool descriptions changed. The host, the build the hub serves, the running node and an installed MCP adapter can all differ. A missing observation remains unknown.

## The dashboard

Open the dashboard's loopback address on the hub's PC for automatic local access. Other PCs still require an authorized dashboard sign-in. The hub's one-time sign-in link and administrator token remain available as fallbacks. A sign-in lasts 8 hours in that browser session, or 7 days when manually signing in with **Remember this browser** (`Relay:Dashboard:SessionHours` and `RememberDays`).

The **Database** page can schedule a full coordination reset for the next hub restart. Type the displayed confirmation phrase to queue it, or cancel it before restarting. It clears tasks, chats, messages, claims, standing rules and history across every repository, while retaining connection credentials and enrolled PCs. It then compacts the database to reclaim unused space. Existing chats must open new sessions afterwards.

| Page | Shows |
| --- | --- |
| Overview | Machines and sessions, live traffic and recent logs. |
| Tasks | [Task graph, assignment checks, change warnings, replay and workflow templates](#follow-a-task-from-plan-to-handoff), plus decisions, unfinished actions, handoffs, evidence, reviews and assessments. |
| Efficiency | Recent incidents, recovery suggestions, live traffic, watcher cadence, reply savings and the saved baseline. |
| Retained context | Browse and search saved collections, then open exact entry versions. |
| Sessions | Each session in detail. **Close idle sessions** closes eligible idle chats; the automatic idle limit is 24 hours by default, unread mail can hold a chat for up to 7 days, and unresolved actions normally keep it open. Closing by label skips chats active in about the last 70 minutes. **Close session** closes one, optionally forcing it past unresolved actions. |
| Analytics | Hourly reports for one repository over 1–14 days. Investigate repeated failures, compare tasks and replay policy thresholds. **Test effort** separately shows measured or estimated test costs. |
| Database | Allocated size, table row counts and a cancellable reset for the next restart. |
| Logs | Recent hub events, with level and text search filters and a filter for successful routine HTTP requests. |
| Manager | Recorded manager selection, repository dispatch controls and a per-board brief covering changes since this viewer's last visit on this browser. |
| Standing | Each board's instructions, grants, proposals and orders, token use, and Approve / Dismiss / Remove controls for the exact board. |
| Documents | Each repository's documents, with their search and read counts. |
| Connect | Connect apps and PCs. On the hub PC, [download a support report](docs/reference.md#support-report) from Connection diagnostics. |

The interaction map displays message metadata rather than private message bodies. Connection readiness preflights do not join a chat; its session is managed through its client. Standing proposals never expire from age or session closure; dismiss obsolete proposals manually. Without approved instructions or active grants, standing adds no instruction or grant content to replies. Expired grants remain visible but inactive, and a grant's scoped authority never overrides client permissions.

Analytics uses a cached hourly snapshot, not realtime data; its timestamp records snapshot completion. Conditional HTTP reads reuse cached data only for the exact repository and day selection. Retained workflow history can be incomplete, and unknown durations are excluded rather than treated as zero. See the [analytics reference](docs/reference.md#analytics) for batch reads and usage coverage.

Efficiency and Retained context refresh while open, at most every five seconds. Savings use matching source/reply measurements since hub startup; missing data stays unknown. Baseline comparisons require a complete hour of hub-wide activity. Analytics remains hourly. Token estimates do not measure model billing.

## Settings

Settings go in `appsettings.json`, environment variables (`Relay__Board__ArchiveAfterDays=60`) or the command line. The table shows hub defaults; Windows Setup and the Visual Studio profile enable discovery and network access for their configured installation.

| Setting | Default | What it does |
| --- | --- | --- |
| `Relay:Discovery:Enabled` | off | Lets other PCs join. |
| `Relay:Network:Enabled` | off | Serves the hub to other PCs over HTTPS (port 5273). |
| `Relay:Attention:Enabled` | on | Controls attention offers and their wake policy; off uses legacy inbox waking instead. |
| `Relay:Board:ArchiveAfterDays` | 1 | Days before a finished, idle task moves to the readable archive. |
| `Relay:Activity:BackgroundRetentionDays` | 1 | Raw days of quiet successful background status traffic before compact rollup; 0 disables early rollup. |
| `Relay:DocCache:Repositories:N:…` | none (the start script and the Visual Studio profile add this checkout; the profile also makes the folder holding it a root) | Repositories whose docs are searchable. |
| `Relay:Embeddings:Enabled` | off | Adds [local semantic matching](docs/local-embeddings.md) for tasks, document sections and retained entries. |
| `Relay:Embeddings:ModelDirectory` | unset | Absolute path on the hub PC to the folder containing `model.onnx` and `vocab.txt`. |
| `Relay:Analytics:Enabled` | on | Hourly analytics snapshots. Works out of the box on Windows x64. |

Every setting: [Reference](docs/reference.md#settings).

## Good to know

- **Keep the hub and its adapters on the same version.** Update both together: on a joined PC, paste its Add another PC command again.
- **Don't rebuild a folder a hub or chat is running from.** Visual Studio can't replace an adapter a chat is using: close those chats, or connect apps from a published `artifacts/adapter`.
- **One hub per database.** Don't put `data/` on a shared drive.
- **Apps connected with an earlier version** may have a stale address or certificate pin. Use **Connect** to update this hub's entry, then reconnect its MCP server. Local loopback HTTP and pinned HTTPS connections are handled separately.
- **Adapter and node error lines hide known secrets.** A token, join code, machine credential or native binding secret the process holds is replaced with `[secret removed]` where a raw error message is written. The hub's own logs are not covered.
- **The local bootstrap token is an administrator token.** Use a private data directory before running `scripts/Start-CoCern.ps1`. The script writes a new token before restricting file permissions. Hiding administrator tools does not downgrade the credential. Use a restricted credential for untrusted clients. Per-chat profiles cannot grant additional authority. See [Clients and tokens](docs/reference.md#clients-and-tokens).

## Development

The [solution review at `9fa2247`](docs/reviews/2026-12-11-solution-review.md) records open issues, recommended fixes and the limits of the checks performed on that revision.

Starting the `CoCern.Host` Visual Studio debug profile snapshots the adapter from the active build configuration into `artifacts/development-adapter/versions/<content hash>`. Changed binaries get a new immutable folder; unchanged binaries reuse their folder. Every debug start requests a fresh MCP backend connection after existing calls finish. The stable development launcher keeps Codex attached and refreshes its tool metadata, including current server guidance in the `session_open` description. A crashed backend also reconnects automatically, without replaying failed calls.

The profile enables this only while a debugger is attached in Development. It updates an existing Codex CoCern entry only when its token-file path matches this hub, preserves credentials and other settings, and backs up the configuration. After the first migration, reconnect CoCern in Codex once to load the launcher; later F5 starts refresh the backend automatically. Stopping the debugger leaves the launcher available for the next start and keeps loaded adapters outside the build output.

The launcher itself remains in its original immutable version. After changing launcher code, run `dotnet <built-adapter-dll> --dev-setup <absolute-deployment-root> <adapter-output-folder> <absolute-token-file>` and reconnect CoCern once. This explicit command also upgrades an existing launcher entry. Normal adapter changes need only F5. `Relay:DevelopmentAdapter:SourcePath` can override the build's adapter output path for a custom layout.

About two minutes after a debug start, the hub prunes old version folders in `artifacts/development-adapter/versions`. It keeps the current version, any version a Codex, Claude Code or Claude desktop app setting or hook names (so the launcher's own version stays), the 5 newest, and anything from the last 24 hours. A folder is first renamed and only then deleted, so a folder a chat or waiter is still running from is left alone. `artifacts/node-adapter/versions` keeps its current version and the 2 newest others, and build leftovers older than a day are removed. Set `Relay:DevelopmentAdapter:KeepVersions` to change the 5, or `Relay:DevelopmentAdapter:PruneVersions` to `false` to keep everything.

About 30 seconds after a debug start that deployed new adapter binaries, the hub also publishes a self-contained node adapter, so enrolled nodes can update. It runs the same `dotnet publish` as `Build-CoCern.ps1 -Publish` (Release, win-x64, self-contained). The build gets its own `--artifacts-path`, so Visual Studio's `bin` and `obj` folders are never touched. The output goes to a new folder, `artifacts/node-adapter/versions/<version>`, and `current.json` is then switched to it in one rename.
- Each adapter version is published only once, and one publish runs at a time.
- A restart within the 30 seconds skips the publish, and stopping the hub stops it.
- Hub startup never waits for it.
- A failure is logged without its text; the build output is in `artifacts/node-adapter/logs`.
- Set `Relay:DevelopmentAdapter:PublishNodeAdapter` to `false` to turn it off.

Follow [AGENTS.md](AGENTS.md) and the [verification guide](docs/testing.md): accumulate significant changes and verify at a deploy or major milestone. Use Roslyn CodeLens to map changed production symbols to exact related test methods, then record the current commit, symbols and selection in an ignored file under `artifacts/`. If there are no covering tests, run no tests. Reviews use source inspection; whole-suite and per-batch gates are not part of the workflow.

See [bounded goal approvals](docs/chat-decisions.md) and [per-chat tool settings](docs/session-tool-settings.md) for their current contracts. [Native/file-claim preparation and recovery](docs/native-activation.md) uses a separate explicit authorization flow; ordinary setup does not activate it, and a startup observation alone does not prove signed tool calls or file-claim enforcement.

After committing the verification source and preparing that selection, run:

```powershell
.\scripts\Build-CoCern.ps1 -Selection artifacts/deploy-smoke-selection.json
```

The runner builds into isolated output, runs only the selected methods, and retains logs, TRX evidence and a receipt. It requires every selected method to execute and pass, and refuses an unchanged repeat of the same source and selection. Tests use disposable fixtures and never change machine, user or client settings. See [Windows packaging](docs/windows-setup.md#for-maintainers) when creating an installation ZIP.

| Folder | What's in it |
| --- | --- |
| `src/` | The hub (`CoCern.Host` and its layers), the dashboard and the adapter. |
| `tests/` | Focused test projects and disposable fixtures. |
| `scripts/` | Build, start and wake scripts. |
| `extensions/duckdb/` | DuckDB's `sqlite` extension for Windows x64. |
| `docs/` | The [Reference](docs/reference.md). |

Built with .NET 11, Microsoft Orleans, SQLite (FTS5), DuckDB, Lucene.Net, Microsoft.ML.Tokenizers, YamlDotNet and MCP.
