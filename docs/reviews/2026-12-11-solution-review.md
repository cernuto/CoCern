# CoCern solution review, December 11, 2026

**Scope** — Entire CoCern working tree at `9fa22479cce5076659149fb4b3fb4f5f027547e1` on local main. File and line references describe this revision.

**Files considered** — 686 tracked files and zero untracked files at review start. All 11 solution projects, tests, scripts and documentation were in scope. Reviewers traced selected paths across the solution. They did not inspect every line. The comparison with `origin/main` covered 59 changed files across three local commits.

**Specialists run** — Correctness, security, policy boundary, test evidence, architecture and interface.

**Verdict** — INSUFFICIENT_EVIDENCE

The isolated build succeeded and the corrected task brief passed its selected check. The review recommends holding deployment until the team resolves the claim-release and evidence-reporting defects and verifies the assessment and export boundaries. Available checks do not establish that a near-capacity task can release its claim, that only the hub can supply a Git confirmation, or that retries and shared reports preserve the intended boundaries. No Critical or High finding was established.

## Findings

### Critical (0)

### High (0)

### Medium (12)

Findings 1–9 concern the feature work, including two gaps in verification. Findings 10–12 concern existing behavior included in the whole-solution request.

#### 1. An optional timeline entry can block claim release

**Correctness and architecture** · Second feature batch

[src/CoCern.Domain/TaskBoardAggregate.cs:43–44,389–403,866](../../src/CoCern.Domain/TaskBoardAggregate.cs#L43) · [src/CoCern.Domain/TaskJournal.cs:24–27,42–52](../../src/CoCern.Domain/TaskJournal.cs#L24) · [src/CoCern.Domain/CoordinationStateMachine.cs:117–120](../../src/CoCern.Domain/CoordinationStateMachine.cs#L117) · [src/CoCern.Domain/State/BoardState.cs:229–232](../../src/CoCern.Domain/State/BoardState.cs#L229) · [src/CoCern.Domain/TaskBoardAggregate.cs:447–464](../../src/CoCern.Domain/TaskBoardAggregate.cs#L447)

A task near its byte limit can lose a short owner field on release and gain a larger history entry. Journal pruning checks the journal’s size in isolation. The aggregate then rejects the entire change when the task exceeds its byte budget, leaving the claim in place. In session-close processing, one oversized task can also prevent target cleanup for other tasks in that board update.

**Why Medium** — The capacity edge case can delay recovery until lease expiry. The stored state remains intact.

**Recommendation** — Trim optional transitions against the serialized task byte budget. Omit the new event if needed so release can still succeed.

#### 2. A criterion without a source can appear Git-confirmed

**Interface** · First feature commit

[src/CoCern.Core/TaskEvidenceTools.cs:49–65](../../src/CoCern.Core/TaskEvidenceTools.cs#L49) · [src/CoCern.Contracts/ToolSchemas.cs:574–583](../../src/CoCern.Contracts/ToolSchemas.cs#L574) · [src/CoCern.Domain/TaskWorkflow.cs:132–147](../../src/CoCern.Domain/TaskWorkflow.cs#L132) · [src/CoCern.Domain/TaskInsights.cs:11–12](../../src/CoCern.Domain/TaskInsights.cs#L11) · [src/CoCern.Host/Dashboard/DashboardBoardHub.cs:97](../../src/CoCern.Host/Dashboard/DashboardBoardHub.cs#L97) · [docs/reference.md:216–222](../reference.md#checking-evidence-and-tracing-work)

A caller can store a criterion with no source and with sourceStatus set to confirmed, freshness set to current and needsReview set to false. The evidence reader skips that criterion before replacing the three fields. The task_get evidence response can therefore echo a confirmation the hub never made.

**Why Medium** — This can mislead API consumers. The dashboard checks for a source, and confirmation grants no new authority.

**Recommendation** — Strip reserved output fields from every criterion before comparison, including when the source is missing. Reject or discard those fields on write.

#### 3. A replay can reopen a resolved incident

**Correctness** · Second feature batch

[src/CoCern.Domain/CoordinationStateMachine.cs:81,184–196](../../src/CoCern.Domain/CoordinationStateMachine.cs#L81) · [src/CoCern.Core/RelayApplication.cs:83–86](../../src/CoCern.Core/RelayApplication.cs#L83) · [src/CoCern.Core/CallTelemetry.cs:47,69–92](../../src/CoCern.Core/CallTelemetry.cs#L47) · [src/CoCern.Storage/IncidentSignals.cs:157–166,188–202](../../src/CoCern.Storage/IncidentSignals.cs#L157)

A blocked update succeeds, a later update clears it, then the original request is retried. The state machine returns its saved receipt. Telemetry emits the old submitted state again, so the incident display can show an obsolete blocker. Replaying a successful ready state can also hide an active problem.

**Why Medium** — The incident list can mislead an operator. The authoritative board remains correct.

**Recommendation** — Separate call observations from accepted transitions. Emit markers once per committed mutation, or deduplicate using the original task version and request identity.

#### 4. Operator assessments can follow changed work

**Policy boundary** · Second feature batch

[src/CoCern.Domain/TaskBoardAggregate.cs:612–641](../../src/CoCern.Domain/TaskBoardAggregate.cs#L612) · [src/CoCern.Domain/TaskDashboardSummary.cs:51–54,107–108](../../src/CoCern.Domain/TaskDashboardSummary.cs#L51) · [src/CoCern.Dashboard/Components/TaskOutcomeView.razor:154–169](../../src/CoCern.Dashboard/Components/TaskOutcomeView.razor#L154)

A workflow can remain completed while a replacement changes its target, criteria or implementation commits. The completion timestamp and version stay the same, so a previous human assessment still appears current and can influence worker ranking.

**Why Medium** — This misattributes review evidence. It does not forge a new operator record.

**Recommendation** — Stamp a material workflow revision or digest on assessment. Keep the old assessment in history and exclude it from current scoring after material changes.

#### 5. A recovery brief hides a checkout mismatch

**Council lead, independent verification** · Second feature batch

[src/CoCern.Domain/TaskJournal.cs:109–132](../../src/CoCern.Domain/TaskJournal.cs#L109) · [src/CoCern.Domain/TaskHandoff.cs:34–46](../../src/CoCern.Domain/TaskHandoff.cs#L34)

The recipient can confirm that it is on a different revision. The hub stores the recipient checkout and the comparison result, but the brief displays only the sender’s observation. A replacement chat can miss that the receiving machine has a different revision or local edits.

**Why Medium** — The full handoff retains both observations and the brief advises checking the checkout. The summary can still mislead a returning worker.

**Recommendation** — Show both revisions, their observation times and an explicit mismatch indicator. Point to the full handoff when the receiving checkout differs.

#### 6. A live branch update can move file overlaps between pages

**Correctness and interface** · First feature commit

[src/CoCern.Core/TaskEvidenceTools.cs:75–117](../../src/CoCern.Core/TaskEvidenceTools.cs#L75) · [src/CoCern.Host/GitEvidenceReader.cs:65–77](../../src/CoCern.Host/GitEvidenceReader.cs#L65) · [src/CoCern.Dashboard/Components/TaskInsightsView.razor:113–115,137–142](../../src/CoCern.Dashboard/Components/TaskInsightsView.razor#L113) · [src/CoCern.Host/Dashboard/DashboardBoardHub.cs:142–155](../../src/CoCern.Host/Dashboard/DashboardBoardHub.cs#L142)

The service resolves branch tips and ranks task pairs on each page. A push may move a pair from page two onto page one while the board revision stays the same. The client checks an optional commit that the conflict response does not supply.

**Why Medium** — The dashboard can omit or repeat a pair, even though all reads succeed. File overlap warnings are advisory.

**Recommendation** — Include a fingerprint over the resolved revisions, coverage and result ordering. Restart the read on a different fingerprint.

#### 7. Default task reads include separately paged histories

**Architecture** · Second feature batch

[src/CoCern.Domain/TaskBoardAggregate.cs:233–234,254–256,286–298,375–386,693–705,855–857](../../src/CoCern.Domain/TaskBoardAggregate.cs#L233) · [src/CoCern.Domain/TaskReviewHistory.cs:8–10,22–27](../../src/CoCern.Domain/TaskReviewHistory.cs#L8) · [src/CoCern.Contracts/RelayLimits.cs:7](../../src/CoCern.Contracts/RelayLimits.cs#L7)

The default response trims known lists and removes the timeline. It can still return every outcome and review packet. With default JSON escaping, 32 reasons containing 256 Chinese characters each can take 49,152 bytes before metadata, exceeding the 32,768-byte response budget. The resulting compact response omits the outcomes section from its list of available sections.

**Why Medium** — The client can lose details and the pointer to retrieve them on large tasks. The stored history remains accessible by explicit section.

**Recommendation** — Define section names and counts in one place. Exclude separately paged history from default reads and list available sections in compact responses.

#### 8. No demonstrated replay and authorization coverage for operator assessments

**Test evidence** · Second feature batch

[src/CoCern.Host/Dashboard/DashboardManagerManagement.cs:85–105](../../src/CoCern.Host/Dashboard/DashboardManagerManagement.cs#L85) · [src/CoCern.Domain/TaskBoardAggregate.cs:681–707](../../src/CoCern.Domain/TaskBoardAggregate.cs#L681)

The dashboard translates an authenticated decision into an internal board operation. The smoke checks would still pass if an identical retry appended another assessment, or an unauthorized call changed history. Roslyn found no direct or transitive test of these two methods.

**Why Medium** — This is an evidence gap at a write boundary. No authorization failure was observed.

**Recommendation** — Extend an authenticated dashboard fixture to check a successful assessment, the same request replayed, reuse with changed correction, and refusal of a different origin. Verify the original receipt and a single stored entry.

#### 9. The new support export has no demonstrated redaction check

**Test evidence** · Second feature batch

[src/CoCern.Host/Dashboard/SupportReport.cs:33–78](../../src/CoCern.Host/Dashboard/SupportReport.cs#L33)

The report projects host, machine, session and trace data. The existing telemetry test does not exercise the downloadable object. Roslyn found no covering test.

**Why Medium** — A future change could include private identifiers in a shared export. No leak was observed in the reviewed projection.

**Recommendation** — Serialize a single in-memory report with distinctive markers in machine names, warnings and unrecognized stages. Check that only approved fields and normalized categories survive.

#### 10. A human decision can disappear without an answer

**Policy boundary** · Pre-existing

[docs/reference.md:197](../reference.md#workflow) · [src/CoCern.Domain/TaskWorkflow.cs:157–158](../../src/CoCern.Domain/TaskWorkflow.cs#L157) · [src/CoCern.Domain/TaskBoardAggregate.cs:581–584,619–622](../../src/CoCern.Domain/TaskBoardAggregate.cs#L581) · [src/CoCern.Domain/State/BoardState.cs:238–259,342–350](../../src/CoCern.Domain/State/BoardState.cs#L238)

The documented rule says a person clears the decision. Replacing a blocked workflow with a ready workflow checks a nonempty recheck reference, and completion checks passing criteria and unresolved actions. Neither path checks for an answer to a removed question.

**Why Medium** — An unresolved decision may leave the waiting list. The separate authorization and grant checks still apply. This behavior predates the new work.

**Recommendation** — Require an answer receipt or an explicit external decision record when removing a human blocker. If this is intended as a reporting convention, label it as advisory in both UI and documentation.

#### 11. The development token is created before its permissions are restricted

**Security** · Pre-existing

[scripts/Start-CoCern.ps1:16–48](../../scripts/Start-CoCern.ps1#L16)

The bootstrap script writes a new administrator token with inherited file permissions and then restricts access. On a shared directory the initial permissions may allow another local user to read it. A failed permission update can leave that initial state in place.

**Why Medium** — This existing issue requires permissive local filesystem access. No actual disclosure was observed.

**Recommendation** — Create the file exclusively with owner-only permissions from the outset and verify ownership and access before reading an existing token.

#### 12. Invalid setup arguments can change the installed package

**Interface** · Pre-existing

[src/CoCern.Setup/Program.cs:52–57,106](../../src/CoCern.Setup/Program.cs#L52) · [src/CoCern.Setup/SetupPackage.cs:82–85](../../src/CoCern.Setup/SetupPackage.cs#L82)

Setup installs the package and replaces its receipt before validating all mode arguments. Running a newer installer with incomplete --join arguments or an invalid host repository ID can change the version selected by --check and --repair even when setup reports an error.

**Why Medium** — The unexpected local state change requires a valid package and invalid mode arguments. This behavior predates the feature work.

**Recommendation** — Validate all arguments for the selected mode before installation, or publish the receipt only after those checks succeed.

### Low (0)

### Informational (0)

## Lower-Confidence Observations

No additional suspected defects were retained. The review did not establish live dashboard behavior, execution of the DuckDB historical queries against a snapshot, or compatibility with every older client.

## Deterministic Check Results

| Check | Status | Evidence |
|---|---|---|
| Governance comparison | PASS | The working tree matched both the reviewed HEAD and origin/main for the governance paths. The two tracked policy files were read at HEAD. |
| Retained context at 65f5cff | PASS | Three checks selected for `SessionContextTools.RunAsync`. |
| Isolated build at 9fa2247 | PASS | 0 errors, 28 warnings. |
| `TaskBoardAggregate.Recent` and brief projection at 9fa2247 | PASS | The original failure at 5e2437a was corrected by materializing the empty task sections before cloning. |
| Three other selected tests at 5e2437a | PASS | `CallTelemetry.RecordCall`, `TaskDashboardSummary.Row` and `BoardTask.Shape` through the state-machine path. The fourth test recorded FAIL for the task brief. Its result is superseded by the corrected rerun above. |
| Re-execution of the other three methods on 9fa2247 | NOT_RUN | The correction touched `TaskBoardAggregate.Recent` only. |
| Live dashboard and DuckDB investigations | NOT_RUN | No live hub, browser or snapshot execution. |
| Assessment authorization and replay, support export privacy | UNAVAILABLE | Roslyn found no covering tests for the reviewed boundaries. |
| CI results for the local revision | UNAVAILABLE | No PR or remote run was supplied. |

These results come from local pre-review logs and receipts under `artifacts/smoke/`. Those files are excluded from version control. The council performed source inspection only. No whole-suite run or full gate was requested or performed.

## Review-Integrity Observations

No manipulation attempts were observed. The trusted policy files were read from HEAD. The governance paths matched both HEAD and `origin/main`. Reviewers used the CoCern solution explicitly in Roslyn CodeLens and checked Visual Studio MCP. No source changes were made during the review.

## Strengths

The workflow distinguishes a person's assessment from Git reference checks. Incident suggestions and replay simulations remain advisory. The dashboard submits versioned assessments, and support exports use an explicit list of fields.
