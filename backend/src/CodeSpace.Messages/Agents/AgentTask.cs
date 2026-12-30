using System.Text.Json.Serialization;
using CodeSpace.Messages.Enums;

namespace CodeSpace.Messages.Agents;

/// <summary>
/// The substrate-neutral "agent task envelope" — what the workflow hands to the agent layer. It says
/// WHAT to do (goal), with WHICH harness + model, and under what permissions; it never mentions a CLI
/// flag. Each <see cref="IAgentHarness"/> translates this into its own invocation, so swapping harness
/// or runner never touches the Workflow domain.
///
/// B0.2 carries the fields the harness consumes to build an invocation. Repo/branch resolution,
/// expected-outputs, and credential refs are added when AgentRunService (B0.3) owns workspace prep.
/// </summary>
public sealed record AgentTask
{
    /// <summary>Natural-language goal / prompt for the agent — the TASK (the user turn), never the persona.</summary>
    public required string Goal { get; init; }

    /// <summary>
    /// The CLEAN task text for display (an agent card's title), distinct from <see cref="Goal"/> — a CONTINUE's Goal
    /// is prefixed with the session's grounding digest ("# Earlier turns…") before it reaches the model, so deriving
    /// a title from Goal's first line would show the grounding heading instead of what the user actually asked. Null
    /// on older/legacy task envelopes (pre-dating this field) ⇒ the reader falls back to Goal's first line.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DisplayTitle { get; init; }

    /// <summary>
    /// B1: the agent's PERSONA / system prompt (its identity + standing instructions), distinct from the task <see cref="Goal"/>.
    /// The resolver stamps it from the bound persona; each harness projects it through its NATIVE system-prompt channel
    /// (Claude Code: <c>--append-system-prompt</c>; Codex: an <c>AGENTS.md</c> in its config home), NOT prepended to the
    /// goal — Anthropic's own guidance is that a system-prompt persona outweighs the same text in the user message. Null
    /// (an inline run with no persona) ⇒ only the always-on operating contract is injected; task_json byte-identical.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SystemPrompt { get; init; }

    /// <summary>
    /// The frozen cross-run-learning experiment arm for the prompt this agent receives. Null identifies a legacy or
    /// standalone task that never entered the experiment; injected / withheld / none are server-assigned values.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LessonArm { get; init; }

    /// <summary>
    /// Exact lesson rows rendered into this agent's system prompt. Empty for withheld / none; null on legacy tasks.
    /// This durable receipt is attribution evidence and is reused across retries even after a lesson expires.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? LessonIds { get; init; }

    /// <summary>Harness kind to run this task — resolved via <see cref="IAgentHarnessRegistry"/> (e.g. "codex-cli").</summary>
    public required string Harness { get; init; }

    /// <summary>
    /// The harness kinds this run may execute on, carried so the EXECUTION-time harness choice is bounded by the same
    /// list that bounded the authoring one. <c>HarnessModelReconciler</c> may swap <see cref="Harness"/> for a registered
    /// harness that can drive the model's provider; it selects from the registry clamped by THIS list, so a repair can
    /// never land on a kind the operator did not admit — without it the clamp was authoring-time only and an admitted
    /// codex-cli agent on an Anthropic-default team was repaired onto claude-code at launch.
    /// <para>Null / empty (the default, every non-supervisor path, and every task envelope persisted before this field)
    /// = UNBOUNDED, byte-identical to the prior behaviour. Only the supervisor spawn stamps it, from the operator's
    /// <c>SupervisorGoalConfig.AllowedAgents</c>. It bounds the repair only — it is not itself the gate that refuses a
    /// model-authored harness, which the spawn executor decides before anything stages.</para>
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? AllowedHarnessKinds { get; init; }

    /// <summary>
    /// The credentialed-model ROW ids this run's model must come from — the model analogue of <see cref="AllowedHarnessKinds"/>.
    /// At dispatch <c>HarnessModelReconciler</c> runs the named model on its pooled row, and a model outside the pool (or
    /// none at all) on the pool's default row, naming the move on the run; the run then uses that row's credential.
    /// <para>Null / empty (the default, and every task envelope persisted before this field) = UNBOUNDED, byte-identical.
    /// The task-launch projections stamp it from the operator's allowed model pool; the supervisor gates its own spawns.</para>
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Guid>? AllowedModelIds { get; init; }

    /// <summary>Model id within the chosen harness's <see cref="IAgentHarness.Models"/> catalog, or null/blank to let the harness pick its own default (the Model=empty rule).</summary>
    public string? Model { get; init; }

    /// <summary>
    /// P3.2: the prior CLI session/thread id this run CONTINUES — the harness threads it back as <c>--resume &lt;id&gt;</c>
    /// (Claude) / <c>exec resume &lt;id&gt;</c> (Codex) so a re-staged agent picks up its earlier conversation instead of
    /// cold-starting. Null (the default) ⇒ a fresh run, argv byte-identical to a pre-field envelope. The re-stage
    /// decision that SETS this (from the prior run's captured <see cref="AgentRunResult.SessionId"/>) is a later slice;
    /// <c>[JsonIgnore(WhenWritingNull)]</c> so an unset hint adds nothing to the persisted task_json.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResumeFromSessionId { get; init; }

    /// <summary>
    /// P3.3a: the prior session's captured transcript bytes (the raw CLI JSONL) this run RESTORES so the agent's
    /// <c>--resume</c> finds its earlier conversation. The harness lays it down as a config-home file where the CLI
    /// reads it (Claude: <c>projects/&lt;sanitized-cwd&gt;/&lt;ResumeFromSessionId&gt;.jsonl</c>). Null (the default) ⇒
    /// no transcript restored, byte-identical. Set together with <see cref="ResumeFromSessionId"/> by the CONTINUE
    /// re-stage. Carries the bytes INLINE only when the prior transcript was small (below the artifact inline
    /// threshold); a large one rides <see cref="RestoredTranscriptArtifactId"/> instead (a REF, kept out of task_jsonb)
    /// and the executor resolves it to these bytes just before invocation. <c>[JsonIgnore(WhenWritingNull)]</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RestoredTranscript { get; init; }

    /// <summary>
    /// P3 (3.2c): a REFERENCE to the prior session transcript in the artifact store, used INSTEAD of inlining a large
    /// transcript into <see cref="RestoredTranscript"/> (which would bloat task_jsonb unboundedly and, on a continue
    /// CHAIN, trend to O(N²)). The producer stamps this ref; the executor resolves it to bytes into
    /// <see cref="RestoredTranscript"/> just before <c>BuildInvocation</c>, so the harness stays a pure bytes consumer.
    /// Null (the default) ⇒ nothing to resolve. <c>[JsonIgnore(WhenWritingNull)]</c> so an unset ref adds nothing to task_json.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? RestoredTranscriptArtifactId { get; init; }

    /// <summary>
    /// 3c: whether this run's harness session transcript is CHECKPOINTED to durable storage while it runs, so an
    /// attempt whose host dies leaves a conversation a later one can continue. False (the default, and every envelope
    /// persisted before this field) ⇒ no checkpoints, byte-identical to a pre-3c run.
    ///
    /// <para>An opt-in rather than a default, because a checkpoint nobody will consume is pure waste: it costs a
    /// whole-file read and an artifact write per minute, per running agent, per worker. Only a producer whose failed
    /// attempt can actually be RETRIED sets it — today <c>agent.run</c> for a node whose own retry policy allows more
    /// than one attempt, and a supervisor unit that carries a subtask id while its run can still afford to respawn
    /// it. The benchmark lanes (one attempt per cell by protocol), review children and supervisor resolver units
    /// leave it false.</para>
    ///
    /// <para><c>[JsonIgnore(WhenWritingDefault)]</c> so an envelope that did not opt in adds nothing to task_json.</para>
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CheckpointSessionTranscript { get; init; }

    /// <summary>
    /// 3c: whether <see cref="RestoredTranscriptArtifactId"/> is a mid-run CHECKPOINT rather than a completed
    /// attempt's captured transcript. The two refs are resolved under opposite policies and the difference is the
    /// point: a captured transcript was written by an attempt that FINISHED, so an unreadable one is a real fault
    /// and the launch fails closed rather than silently cold-starting a named session. A checkpoint is best-effort
    /// by construction — its blob may have been reaped, or its destination may be unreachable — and failing closed
    /// on one would spend the very retry attempt it exists to improve. Unreadable ⇒ the attempt runs COLD and says
    /// so. <c>[JsonIgnore(WhenWritingDefault)]</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RestoredTranscriptIsCheckpoint { get; init; }

    /// <summary>
    /// 3c: the agent run this attempt was staged to continue from a session checkpoint — the prior attempt whose
    /// host died. Promoted to <c>agent_run.resumed_from_agent_run_id</c> at creation (the same way
    /// <see cref="AgentDefinitionId"/> is), so "which attempt took over from which" is a column rather than a
    /// sentence buried in an event. Cleared in-memory at launch when the checkpoint turns out to be unreadable, so
    /// the envelope the agent actually runs under claims nothing it did not get. Null for every ordinary dispatch.
    /// <c>[JsonIgnore(WhenWritingNull)]</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ResumedFromAgentRunId { get; init; }

    /// <summary>
    /// 3c: when this attempt was minted as the CONTINUATION of a checkpointed run whose host died — null for every
    /// ordinary dispatch. Rides the task because it must reach the launch that stamps
    /// <c>SandboxConfinement.ResumedFromCheckpointAt</c>, which is the permanent per-run record (the runner handle it
    /// would otherwise live on is reaped 24h after the run goes terminal).
    /// <c>[JsonIgnore(WhenWritingNull)]</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ResumedFromCheckpointAt { get; init; }

    /// <summary>
    /// P3 (D1): the supervisor SUBTASK id this agent was spawned for — the linking key for retry-resume. When the
    /// supervisor RETRIES a subtask, the producer finds the prior attempt at the SAME subtask in the same run and
    /// resumes its conversation. Only the supervisor's spawn/retry stamps it; a top-level agent.run run leaves it null
    /// (its continuity keys on the fork-cell lineage instead). <c>[JsonIgnore(WhenWritingNull)]</c> so a non-supervisor
    /// task's task_json is byte-identical.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SubtaskId { get; init; }

    /// <summary>
    /// P1a identity: the ATOMIC plan-lineage stamp — which durable plan row (id + version) and which unit this
    /// attempt was dispatched under, bound from the plan DECISION's own recorded ref (an immutable tape fact,
    /// never a later "current plan" query). One record instead of loose fields so the three coordinates can never
    /// drift apart; <see cref="SubtaskId"/> stays for legacy/resume compatibility. Null for a plan-less dispatch;
    /// null-omitted so every other lane's task_json is byte-identical.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Contracts.WorkUnitRef? WorkUnit { get; init; }

    /// <summary>
    /// Optional Agent persona (<c>AgentDefinition</c>) this run resolves from — null = a pure-inline run (no persona).
    /// When set, the dispatch-time <c>IAgentDefinitionResolver</c> merges the persona's system prompt + model into this
    /// task before the run is persisted; the id is preserved here as run provenance.
    /// </summary>
    public Guid? AgentDefinitionId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AgentDefinitionName { get; init; }

    /// <summary>
    /// Optional <c>ModelCredential</c> this run authenticates with — a REFERENCE (id), never the key, so it's safe to
    /// freeze into the persisted task. Resolved by the dispatch-time <c>IAgentDefinitionResolver</c> with the precedence
    /// node-override &gt; persona default &gt; null; the executor decrypts it just-in-time and injects it into the sandbox
    /// env, never persisting the secret. Null = fall back to a team default / operator-global key at resolve time.
    /// </summary>
    public Guid? ModelCredentialId { get; init; }

    /// <summary>
    /// Optional reference to a SPECIFIC credentialed model — a <c>ModelCredentialModel</c> row that is a model id
    /// PAIRED with its backing credential. When set, the dispatch-time <c>IAgentDefinitionResolver</c> EXPANDS it into
    /// <see cref="Model"/> + <see cref="ModelCredentialId"/> from that row (the operator picked one concrete model from
    /// a credential's list), taking node-level precedence over a persona's defaults. Null (the default) → the loose
    /// <see cref="Model"/> + <see cref="ModelCredentialId"/> path, byte-identical to before. Carried as provenance after
    /// expansion. <c>[JsonIgnore(WhenWritingNull)]</c> so an unset reference adds nothing to the persisted task_json.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ModelCredentialModelId { get; init; }

    /// <summary>
    /// D3 — a model-tier escalation the DISPATCHER already decided this attempt owes, carrying WHY and the prior
    /// attempt's model (the tier floor). Set by the agent.run node when it respawns after an attempt whose own
    /// evidence said the model was the limit; the EXECUTOR resolves it into a concrete pick against the team's
    /// credentialed pool at launch (only it can read the pool), and records the outcome on the result. It overrides
    /// <see cref="Model"/> when a stronger candidate exists — an ordinary model choice is a floor for untested work,
    /// not a ceiling once the run's own check has disproved it. Null (the default) on every ordinary dispatch;
    /// <c>[JsonIgnore(WhenWritingNull)]</c> so an un-escalated task's <c>task_json</c> stays byte-identical.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentModelEscalation? Escalation { get; init; }

    /// <summary>
    /// Tool allow-list the harness restricts the agent to — null = the harness's default toolset, empty = no tools,
    /// non-empty = exactly these. A harness that supports allow-lists projects it (Claude Code → <c>--allowed-tools</c>);
    /// one that doesn't (Codex, which restricts via sandbox) carries it without enforcement. Resolved from the persona's
    /// tools UNIONed with any node-level tools by the dispatch-time resolver.
    /// </summary>
    public IReadOnlyList<string>? Tools { get; init; }

    /// <summary>
    /// Skills the agent carries — resolved from the persona's bindings by the dispatch-time resolver and frozen here,
    /// then projected by the harness into its native <c>SKILL.md</c> layout under the per-run config home (the CLI does
    /// the progressive disclosure). <c>null</c> (default) → no skills, byte-identical to a pre-field task envelope;
    /// <c>[JsonIgnore(WhenWritingNull)]</c> so an unset list adds nothing to the persisted task_json.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<AgentSkill>? Skills { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AgentHostType { get; init; }

    /// <summary>Sandbox runner to execute on — e.g. "local", "docker", "k8s". Null → the executor's default. The knob for choosing / overriding the execution backend per run.</summary>
    public string? RunnerKind { get; init; }

    /// <summary>Bound repository the agent works in — the executor clones it into the workspace before running the harness. Null → no workspace (analysis-only / no-repo run). One workspace source among future others (raw URL, upstream-produced); all resolve to a <c>WorkspaceRequest</c>. The legacy single-repo field — superseded by <see cref="Workspace"/>, kept for back-compat (a null <see cref="Workspace"/> derives a single-repo workspace from this).</summary>
    public Guid? RepositoryId { get; init; }

    /// <summary>The authored multi-repo workspace (multi-repo PR1) — WHICH repos the agent works across + each repo's access + the cwd mode. Null (the default) derives a single-repo workspace from <see cref="RepositoryId"/>, so an existing run is byte-identical. When set, it is the canonical workspace intent and <see cref="RepositoryId"/> is ignored.</summary>
    public WorkspaceSpec? Workspace { get; init; }

    /// <summary>看板任务来源的稳定请求号。普通内置和 Trial 任务保持为空。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ExecutionRequestId { get; init; }

    /// <summary>看板卡片标识；线上任务载荷统一使用 cardId。</summary>
    [JsonPropertyName("cardId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? BoardCardId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? BoardWorkflowGeneration { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BoardWorkflowAncestor>? BoardWorkflowAncestors { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? BoardId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)]
    public long? AssignmentRevision { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CommitSha { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AcceptanceCriteria { get; init; }

    /// <summary>
    /// 轻量项目与仓库上下文包，随派工载荷一次性下发；未设置时为 null 并从 JSON 省略以保持存量 task_json 字节兼容。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentTaskProjectContext? ProjectContext { get; init; }

    /// <summary>Isolated working directory the agent runs in (the executor prepares it from <see cref="RepositoryId"/>). Null → the runner's default.</summary>
    public string? WorkspaceDirectory { get; init; }

    /// <summary>
    /// The directory of every repository materialised in the workspace, stamped by the executor beside
    /// <see cref="WorkspaceDirectory"/> at launch: a single-repo workspace's one entry is that directory, a multi-repo
    /// workspace's sit below its root. A harness that names directories to its CLI reads it — Claude Code adds each one
    /// inside the workspace so every repository's memory loads, and Codex, whose cwd at a multi-repo root is no repository,
    /// is handed the <c>AGENTS.md</c> of each one below it. Empty for a scratch workspace that holds no repository;
    /// null when no workspace was materialised, including a task that names its own <see cref="WorkspaceDirectory"/>.
    /// <c>[JsonIgnore(WhenWritingNull)]</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? WorkspaceRepositoryDirectories { get; init; }

    /// <summary>
    /// Load NO repository instruction surface into the harness — no <c>CLAUDE.md</c> memory or rules for Claude Code,
    /// no <c>AGENTS.md</c> project doc and none of the skills under <c>.agents/skills</c> or <c>.codex/skills</c> for
    /// Codex — while the files stay in the workspace as content to read. Set by the
    /// OUTPUT reviewer, whose clone is the branch under review: that branch's instruction files were written by the
    /// producer being judged, so loading them would let the reviewed party author its own reviewer's instructions.
    /// <c>[JsonIgnore(WhenWritingDefault)]</c>, so every other task serializes byte-identical.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExcludeRepositoryInstructions { get; init; }

    /// <summary>
    /// The single named autonomy tier chosen for this run — the one axis an operator sets. <see cref="Permissions"/>
    /// is DERIVED from it (via <c>AgentAutonomyPolicy</c>) and may then be overridden per-field. Carried as provenance
    /// so the run's intent is auditable independently of the concrete knobs.
    /// </summary>
    public AgentAutonomyLevel Autonomy { get; init; } = AgentAutonomyLevel.Standard;

    /// <summary>Server-issued execution provenance. AgentRunService replaces any caller-supplied copy at admission.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentExecutionAuthority? ExecutionAuthority { get; init; }

    /// <summary>What the agent is allowed to do — mapped by the harness onto its sandbox flags. Derived from <see cref="Autonomy"/> plus any per-field overrides.</summary>
    public AgentPermissions Permissions { get; init; } = new();

    /// <summary>
    /// Extra environment for the agent process — the LAST layer the runner applies, so an entry here wins over the
    /// harness's own injected variables and over the inherit-allowlist.
    ///
    /// <para><b>Server-minted only. No authoring surface reaches this.</b> Every producer of a task leaves it empty
    /// (the agent.run node, the supervisor's spawn, the benchmark cell, the review child), no node config schema and
    /// no launch DTO carries an env key, and no endpoint accepts a task envelope — so nothing an operator types can
    /// land here. Exactly two writers exist, both server-side and both transient: the executor layers the decrypted
    /// model credential on in memory for the launch (never re-persisted), and a format-fault retry adds
    /// <c>MAX_THINKING_TOKENS=0</c>. A review child is additionally REFUSED if it carries any entry at all
    /// (<c>review-permissions-exceed-scope</c>).</para>
    ///
    /// <para><b>If an authoring surface is ever added, it must take a variable REFERENCE, not a value.</b> What is
    /// serialized here is persisted whole into <c>agent_run.task_json</c> and replayed onto every respawn, so an
    /// authored plaintext token would be a credential at rest that nobody can rotate or revoke — with no owning row
    /// to revoke it FROM. The platform already has the indirection that answer needs (the <c>variable</c> table's
    /// Secret rows, AES-256-GCM at rest, decrypted only for the engine): the surface should carry the row's identity
    /// and resolve it at STAGING, exactly as the model credential above is resolved, leaving this envelope free of
    /// secrets in the durable copy.</para>
    /// </summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// The resolved workflow secret values this task's text embeds — a goal that referenced <c>{{team.X}}</c>, a child
    /// of a parent that handed one down. <b>In-memory only, never serialized</b>: whoever stages the task fills it from
    /// the scope that resolved it; the agent-run store masks exactly these values in the persisted <c>task_jsonb</c>
    /// and keeps the exact task, with them, in the encrypted sealed column; the executor opens that copy and folds
    /// them into the run's redactor, so nothing the agent echoes freezes them into its log or result. Null — every
    /// task with no secret in it — changes nothing.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<string>? WorkflowSecrets { get; init; }

    /// <summary>Wall-clock cap for the whole agent run, in seconds. Default 3600 (1h). <c>null</c> ⇒ NO wall-clock (unbounded) — the run is then bounded only by the stall watchdog (no-progress) + the cost cap; use for a genuinely long task. Never defaulted to null: an absent value falls back to the bounded default, so only an EXPLICIT null (the operator's "no timeout" choice) is unbounded.</summary>
    public int? TimeoutSeconds { get; init; } = 3600;

    /// <summary>
    /// The operator's monitored USD ceiling for this agent-run chain. The coding CLI is an opaque external process,
    /// so one in-flight invocation may cross the ceiling before CodeSpace observes its final token usage; once observed,
    /// an over-cap result cannot qualify and no retry is admitted. Null means no cost ceiling and is omitted so legacy
    /// task envelopes stay byte-identical.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? MaxCostUsd { get; init; }

    /// <summary>
    /// Realized, priceable spend from earlier attempts in this node's retry chain. The retiring attempt's durable result
    /// supplies it to the next envelope, so every retry prices against the same cumulative ceiling. Null means no prior
    /// priced attempt and is omitted from first-attempt and uncapped envelopes.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? BudgetSpentUsd { get; init; }

    /// <summary>The conversation a run posts its tool-approval cards into — null = no approval surface (which fails closed in a later slice). Stored only; nothing reads it yet.</summary>
    public Guid? ApprovalConversationId { get; init; }

    /// <summary>
    /// This run's choice of tool catalog: <c>true</c> serves the full side-effecting fabric, <c>false</c> holds the
    /// run to the read-only slice, and <c>null</c> takes the committed default
    /// (<c>AgentRunExecutor.FullToolCatalogByDefault</c>, currently full). It NARROWS as well as widens — there used
    /// to be a deployment-wide environment flag this could only OR with, so no run could opt out of an operator's
    /// choice. Two runs in the same process still differ freely, which is what the benchmark instrument's
    /// CLI-vs-CLI+MCP comparison requires (one arm true, the other false).
    /// </summary>
    public bool? EnableMcpEndpoint { get; init; }

    /// <summary>
    /// Per-run OPT-OUT of pushing the run's diff to a produced branch — push is DEFAULT-ON for a non-empty diff
    /// (the publish guard chain, <c>IPublishGuard</c>, is the explicit opt-out surface: <c>false</c> trips the
    /// <c>ProfileOptOutPublishGuard</c>; <c>null</c>/<c>true</c> defer to the rest of the chain — no token, or the
    /// repo's own <c>PublishMode</c>, may still skip the push). This is the knob the one-agent-one-branch fan-out
    /// leaves unset so each branch agent publishes its own branch (the universal multi-agent primitive) by default.
    /// </summary>
    public bool? PushProducedBranch { get; init; }

    /// <summary>
    /// Per-run opt-in to reviewing the agent's OUTPUT (its produced change) with an INDEPENDENT critic at completion.
    /// <see cref="ReviewMode.None"/> (the default) ⇒ no review (byte-identical). GATE: a disapproved change re-grades a
    /// would-be <c>Succeeded</c> run to <see cref="AgentRunStatus.NeedsReview"/> so a human looks before the downstream
    /// PR-open (which only proceeds on Succeeded) consumes it — the captured work is preserved. IMPROVE (S6): the same
    /// review, but a disapproval first buys the agent a bounded revise round (the critique fed back into the same
    /// conversation) before the flag stands. <c>[JsonIgnore(WhenWritingDefault)]</c> so an unconfigured task's persisted
    /// task_json is byte-identical.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ReviewMode OutputReviewMode { get; init; } = ReviewMode.None;

    /// <summary>
    /// THIS task's OBJECTIVE definition-of-done (triad S5 — the sprint-contract carried to the single agent): a
    /// server-run check the executor grades against the produced branch at completion, fail-closed — a failing
    /// oracle re-grades the run to Failed ("acceptance-failed"), so success can never be a model self-report.
    /// Sources: the plan item's authored acceptance (plan-map branches bind it per item) or the operator's
    /// quick-tier checks floor. Null ⇒ no oracle (byte-identical). Supervisor-dispatched units deliberately do
    /// NOT carry it — their per-unit gate grades at the fold (one grade, not two).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SupervisorAcceptanceSpec? Acceptance { get; init; }

    /// <summary>
    /// S2 — whether THIS task is expected to produce a code diff/branch at all. Meaningless without
    /// <see cref="Acceptance"/> (a task with no contract is never graded regardless). Null defaults to <c>true</c>
    /// (<c>AgentAcceptanceContract.ExpectsChanges</c>, Core) — byte-identical fail-closed on a missing branch/repo.
    /// Set <c>false</c> for a check that verifies something OTHER than a diff (e.g. an investigation report), so a
    /// legitimately branch-less run is graded against its recorded patch (if one exists) or treated as
    /// not-applicable (never penalized) instead of unconditionally failing closed.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? ExpectsChanges { get; init; }

    /// <summary>
    /// P5-4 (staking provenance): WHO authored <see cref="Acceptance"/> — the authority the staked Required
    /// requirement rows record. Stamped by the projection builder that KNOWS the source (the quick tier's spec is
    /// the OPERATOR's launch argv floor → Operator; a plan-map item's spec is the planner model's → omitted), and
    /// carried as a SIBLING of the spec, never a field inside it — a model-authored acceptance payload must have
    /// no way to mint its own authority (the C2 allowlist posture). Null defaults to ModelProposal at staking:
    /// authority is only ever UNDER-claimed, never inflated.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Contracts.ContractAuthority? AcceptanceAuthority { get; init; }

    /// <summary>The credentialed-model ROW the output critic runs on. Null ⇒ the critic auto-picks the team's strongest structured-eligible model. Only consulted when <see cref="OutputReviewMode"/> is not None. <c>[JsonIgnore(WhenWritingNull)]</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ReviewerModelId { get; init; }

    /// <summary>
    /// S8: review this run's output with a REAL independent agent (a read-only run cloning the produced branch on a
    /// DIFFERENT harness when one is registered) instead of only the in-process model critic — the executor ladders
    /// agent → model critic → fail-open, so an agent review is never worse. Only consulted when
    /// <see cref="OutputReviewMode"/> is not None. The reviewer's own task pins this false (recursion-proof).
    /// <c>[JsonIgnore(WhenWritingDefault)]</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReviewerAgent { get; init; }

    /// <summary>
    /// S6: how many bounded REVISE rounds the executor may run inside this run when the objective oracle fails or the
    /// Improve-mode critic flags the output — each round feeds the failure detail back to the SAME agent (a same-session
    /// harness continuation in the same workspace) and re-verifies through the full push→grade→review chain. Null ⇒ the
    /// executor's default: 1 round under <see cref="ReviewMode.Improve"/> (Improve MEANS improve), else 0 (S5's hard-gate
    /// semantics, byte-identical). Clamped server-side. Each round re-arms <see cref="TimeoutSeconds"/>, so the run's
    /// wall-clock ceiling is (1 + rounds) × timeout. Supervisor-dispatched units pin this to an EXPLICIT 0 — the
    /// supervisor's own retry loop owns their revision (a null would let Improve imply an in-run round and stack the
    /// two loops). <c>[JsonIgnore(WhenWritingNull)]</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxReviseRounds { get; init; }
}

/// <summary>What the agent may do — the declarative half of the sandbox policy a harness maps to its flags.</summary>
public sealed record AgentPermissions
{
    public AgentNetworkAccess Network { get; init; } = AgentNetworkAccess.Off;

    public AgentWriteScope WriteScope { get; init; } = AgentWriteScope.Workspace;

    /// <summary>
    /// Egress posture WHEN <see cref="Network"/> is On: <see cref="AgentEgressPolicy.Full"/> (the default — reach any
    /// host, today's behaviour) or <see cref="AgentEgressPolicy.Allowlist"/> (deny-by-default; reachable = the run's
    /// model-API host + git host(s) + <see cref="EgressAllowHosts"/>, enforced by the sandbox's filtered netns and
    /// FAIL-CLOSED on a runner that can't enforce it). Network Off ⇒ no egress regardless of this. <c>[JsonIgnore(WhenWritingDefault)]</c>
    /// so a Full (default) run's permissions serialize byte-identically to a pre-field envelope.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public AgentEgressPolicy Egress { get; init; } = AgentEgressPolicy.Full;

    /// <summary>
    /// Operator-configured EXTRA hosts reachable under <see cref="AgentEgressPolicy.Allowlist"/> egress (package
    /// registries, internal services) — UNIONed with the auto-derived model + git hosts. Null/empty under Allowlist ⇒
    /// only model + git are reachable. Ignored under <see cref="AgentEgressPolicy.Full"/>. <c>[JsonIgnore(WhenWritingNull)]</c>
    /// so an unset list adds nothing to the persisted permissions.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? EgressAllowHosts { get; init; }
}

public enum AgentNetworkAccess
{
    Off,
    On,
}

/// <summary>
/// The egress posture for a networked run — a governance knob that hangs off <see cref="AgentPermissions"/> per the
/// autonomy axis. Default <see cref="Full"/> keeps every existing run byte-identical; <see cref="Allowlist"/> is the
/// opt-in deny-by-default mode the sandbox enforces via its filtered network namespace.
/// </summary>
public enum AgentEgressPolicy
{
    /// <summary>Reach any host (today's behaviour when network is On).</summary>
    Full,

    /// <summary>Deny-by-default: reachable hosts = the run's model-API host + git host(s) + <see cref="AgentPermissions.EgressAllowHosts"/>, enforced by the sandbox's filtered netns. Fail-closed on a runner that can't enforce (severed, never widened).</summary>
    Allowlist,
}

/// <summary>
/// The single named autonomy axis — ascending capability, each tier DERIVING a default <see cref="AgentPermissions"/>
/// (see <c>AgentAutonomyPolicy</c>). Replaces scattered network/read-only toggles with one operator-legible dial;
/// future governance knobs (network allowlist, side-effect approval, privileged runner) hang off the SAME axis
/// without widening call sites. Per-field overrides may still be layered on top of the derived defaults.
/// </summary>
public enum AgentAutonomyLevel
{
    /// <summary>Analysis-only: may not write, no network — the most restricted tier.</summary>
    Confined,

    /// <summary>May write inside its workspace, no network. The safe default (matches the historical permission default).</summary>
    Standard,

    /// <summary>Workspace write + network — for runs that fetch dependencies or call out.</summary>
    Trusted,

    /// <summary>Highest capability (admin / controlled runners only). Today the same concrete knobs as <see cref="Trusted"/>; diverges as privileged-runner / no-approval axes are added.</summary>
    Unleashed,
}

public enum AgentWriteScope
{
    /// <summary>May only write inside its workspace directory.</summary>
    Workspace,

    /// <summary>May not write at all (analysis-only).</summary>
    ReadOnly,
}
