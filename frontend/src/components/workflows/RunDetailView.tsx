import { useMemo, useState, type ReactNode } from "react";

import { Ic } from "@/_imported/ai-code-space/icons";
import { isAgentRunActive, type AgentRunStatus } from "@/api/agents";
import { adaptWorkflowRunViewToCanvas, type WorkflowRunViewAvailability, type WorkflowRunViewMetadata } from "@/api/workflowRunViewMetadataApi";
import type { NodeManifestDto, WorkflowRunDetail, WorkflowRunIdentity, WorkflowRunNodeSummary, WorkflowRunPendingWait, WorkflowRunWaitInfo } from "@/api/workflows";
import { ApiError } from "@/api/request";
import { useAgentRun } from "@/hooks/use-agents";
import { useBoardCardDetail } from "@/hooks/use-boards";
import { statusLabel } from "@/components/boards/boardColumnsMeta";
import { TeamPermissions, useTeamPermissions } from "@/hooks/use-team-management";
import { useWorkflowRunViewMetadata } from "@/hooks/use-workflow-run-view-metadata";
import { isRunActive, useNodeManifests, useResumeRun, useRevealCallbackUrl, useWorkflowRunDetail, useWorkflowRunIdentity, useWorkflowRunPendingWait } from "@/hooks/use-workflows";

import { AgentRunTimeline } from "./AgentRunTimeline";
import { AgentToolCalls } from "./AgentToolCalls";
import { GovernedToolsPanel } from "./GovernedToolsPanel";
import { ModelCallsPanel } from "./ModelCallsPanel";
import { JsonView } from "./JsonView";
import { RunActionsContext } from "./runActionsContext";
import { RunActivityTimeline } from "./RunActivityTimeline";
import { RunOpenContext } from "./runOpenContext";
import { RunCanvas } from "./RunCanvas";
import { RunStatusBadge } from "./RunStatusBadge";
import { RunTrace } from "./RunTrace";
import { groupMapBranches, nodeIterationLabel, type MapRollup } from "./mapBranches";
import { concurrentNodeKeys, runNodeKey } from "./runConcurrency";
import { RunRemedyCard } from "@/components/remedy/RunRemedyCard";

export { RunStatusBadge };

/**
 * How many sub-workflow levels we embed inline before falling back to a plain id. The engine caps
 * real nesting at 8; embedding (each level is a live, polling RunDetailView) stops well before that.
 */
const MAX_EMBED_DEPTH = 3;

/**
 * Shared run-detail shell. Every continuously refreshed surface owns only bounded metadata. Activity and nested
 * editor/child surfaces fetch full input/output and node bodies once, only after an operator opens a raw disclosure;
 * pending actions use a separate bounded reader whose approval prompt is capped before it crosses the database seam.
 *
 * Rendered both on the standalone run-detail route AND inside the editor's in-page run dialog,
 * so the two never drift. It deliberately uses the `.acs-root`-scoped `.wf-*` styles, so any
 * host must live inside `.acs-root` (the route does; the editor overlay renders in-tree rather
 * than portaling to <body> for exactly this reason).
 */
export type RunView = "activity" | "canvas" | "changes" | "model-calls" | "governed-tools" | "trace";

export function RunDetailView({ runId, nested = false, depth = 0, onOpenRun, defaultView = "activity", view: controlledView, onViewChange, selectedPhaseId, selectedAgentRunId, onSelectAgent }: { runId: string; nested?: boolean; depth?: number; onOpenRun?: (runId: string) => void; defaultView?: RunView; view?: RunView; onViewChange?: (v: RunView) => void; selectedPhaseId?: string | null; selectedAgentRunId?: string | null; onSelectAgent?: (agentRunId: string | null) => void }) {
  // The view tab is controlled when a host lifts it via onViewChange (the run-detail route deep-links it as
  // ?view=); otherwise own it locally (a nested embed, the workflow editor). Presence of the setter marks control.
  const [localView, setLocalView] = useState<RunView>(defaultView);
  const view = onViewChange ? (controlledView ?? defaultView) : localView;
  const setView = onViewChange ?? setLocalView;
  // The Activity terminal's expand/collapse is a single selected-agent id. A host (e.g. an outline that shares the
  // selection) can LIFT it via onSelectAgent; when it doesn't (the modal, a nested embed), own it locally so a tile
  // click still expands its terminal. Presence of the setter marks the controlled case.
  const [pickedAgent, setPickedAgent] = useState<string | null>(null);
  const selAgent = onSelectAgent ? (selectedAgentRunId ?? null) : pickedAgent;
  const selectAgent = onSelectAgent ?? setPickedAgent;

  if (nested || view === "activity") {
    return <ActivityRunDetailView runId={runId} nested={nested} depth={depth} onOpenRun={onOpenRun} view={view} setView={setView}
      selectedPhaseId={selectedPhaseId} selectedAgentRunId={selAgent} onSelectAgent={selectAgent} />;
  }
  if (view === "canvas") return <CanvasRunDetailView runId={runId} setView={setView} onOpenRun={onOpenRun} />;
  return <IdentityRunDetailView runId={runId} view={view} setView={setView} />;
}

function ActivityRunDetailView({ runId, nested, depth, onOpenRun, view, setView, selectedPhaseId, selectedAgentRunId, onSelectAgent }: {
  runId: string;
  nested: boolean;
  depth: number;
  onOpenRun?: (runId: string) => void;
  view: RunView;
  setView: (view: RunView) => void;
  selectedPhaseId?: string | null;
  selectedAgentRunId: string | null;
  onSelectAgent: (agentRunId: string | null) => void;
}) {
  const metadata = useWorkflowRunViewMetadata(runId, true);
  const status = metadata.data?.status;
  const suspended = status === "Suspended";
  const pendingWait = useWorkflowRunPendingWait(runId, suspended);
  // Stable context value for Activity's open terminal. Keyed on status because the bounded metadata object changes
  // identity on every active-run poll even when the terminal admission state has not changed.
  const runActions = useMemo(() => (!nested && status ? { runId, isTerminal: !isRunActive(status) } : null), [nested, runId, status]);

  if (metadata.isLoading) {
    return <div className="ct-empty"><div className="ct-empty-h">Loading run…</div></div>;
  }

  if (metadata.error || !metadata.data) {
    return (
      <div className="cn-banner cn-banner-err" style={{ margin: 0 }}>
        <div className="cn-banner-h">Run not found</div>
        <div className="cn-banner-p">The bounded run metadata is unavailable.</div>
      </div>
    );
  }

  const r = metadata.data;
  const rerunnableNodeIds = new Set(r.cells.filter((cell) => cell.rerunnableFromHere).map((cell) => cell.nodeId));
  const wait = pendingWait.data?.wait ?? null;

  return (
    <div className={nested ? "wf-detail-body wf-detail-body-nested" : "wf-detail-body"}>
      {/* Non-nested: the tab strip IS the panel head, so its top edge lines up with the left/right rail-card heads
          (the status·source·version·date the summary line used to show is already in the page header + the Run
          rail, so it's dropped here to fix the center-vs-rails misalignment). Nested (the editor dialog) has no
          header/rails, so it keeps the compact summary line. */}
      {nested ? (
        <div className="wf-run-summary">
          <RunStatusBadge status={r.status} />
          <span>·</span>
          <span className="wf-trigger-chip wf-trigger-chip-soft">{r.sourceType}</span>
          <span>·</span>
          <span className="wf-version">v{r.workflowVersion}</span>
          {r.startedAt && (
            <>
              <span>·</span>
              <span>{new Date(r.startedAt).toLocaleString()}</span>
            </>
          )}
        </div>
      ) : <RunViewTabs view={view} setView={setView} />}

      {/* A failure on a provider connection says what to do about it, and who may — read live for whoever is looking. It renders nothing
          for any other failure, so the banner below stays the whole story, as it always was. */}
      {r.hasError && <RunRemedyCard runId={runId} onOpenRun={onOpenRun} />}
      {r.hasError && <div className="cn-banner cn-banner-err" style={{ margin: 0 }}><div className="cn-banner-h">Run failed</div><div className="cn-banner-p">Expand Run input &amp; output to read the recorded run-level error.</div></div>}
      {suspended && pendingWait.isLoading && <div className="wf-run-canvas wf-run-canvas-loading" role="status">Loading pending action…</div>}
      {suspended && pendingWait.error && <div className="cn-banner cn-banner-err" style={{ margin: 0 }}><div className="cn-banner-h">Pending action unavailable</div><div className="cn-banner-p">The full wait payload was not used as a fallback.</div></div>}
      {suspended && !pendingWait.isLoading && !pendingWait.error && !wait && <div className="cn-banner" style={{ margin: 0 }}><div className="cn-banner-h">Run suspended</div><div className="cn-banner-p">No pending action is currently recorded.</div></div>}
      {suspended && wait && <SuspendedPanel runId={runId} wait={wait} depth={depth} onOpenRun={onOpenRun} />}

      {/* Activity — the run's execution story as one chronological timeline: milestone events, each phase's agents
          as an inline terminal / tile wave, decisions at their point. The outline scrolls it; Trace has the raw audit. */}
      {!nested && (
        <RunActionsContext.Provider value={runActions}>
          <RunOpenContext.Provider value={onOpenRun ?? null}>
            <RunActivityTimeline runId={runId} selectedPhaseId={selectedPhaseId} selectedAgentRunId={selectedAgentRunId} onSelectAgent={onSelectAgent} rerunnableNodeIds={rerunnableNodeIds} />
          </RunOpenContext.Provider>
        </RunActionsContext.Provider>
      )}

      <Fold title="Run input & output"><LazyRunPayload runId={runId} /></Fold>
      <Fold title="Workflow nodes"><LazyWorkflowNodes runId={runId} pendingWaitToken={wait?.token ?? null} depth={depth} onOpenRun={onOpenRun} /></Fold>
    </div>
  );
}

function LazyRunPayload({ runId }: { runId: string }) {
  const run = useWorkflowRunDetail(runId, true);
  if (run.isLoading) return <RunReadLoading />;
  if (run.error || !run.data) return <BoundedRunReadFailure error={run.error} />;
  return <>
    {run.data.error && <div className="cn-banner cn-banner-err" style={{ margin: 0 }}><div className="cn-banner-h">Run failed</div><div className="cn-banner-p" style={{ fontFamily: "inherit" }}>{run.data.error}</div></div>}
    <section className="wf-section"><h2 className="wf-section-h">Normalized payload</h2><JsonView data={run.data.normalizedPayload} /></section>
    {hasContent(run.data.outputs) && <section className="wf-section"><h2 className="wf-section-h">Outputs</h2><JsonView data={run.data.outputs} /></section>}
  </>;
}

function LazyWorkflowNodes({ runId, pendingWaitToken, depth, onOpenRun }: { runId: string; pendingWaitToken: string | null; depth: number; onOpenRun?: (runId: string) => void }) {
  const run = useWorkflowRunDetail(runId, true);
  if (run.isLoading) return <RunReadLoading />;
  if (run.error || !run.data) return <BoundedRunReadFailure error={run.error} />;
  return <WorkflowNodesBlock run={run.data} pendingWaitToken={pendingWaitToken} depth={depth} onOpenRun={onOpenRun} />;
}

function WorkflowNodesBlock({ run, pendingWaitToken, depth, onOpenRun }: { run: WorkflowRunDetail; pendingWaitToken: string | null; depth: number; onOpenRun?: (runId: string) => void }) {
  const concurrent = concurrentNodeKeys(run.nodes);
  const mapRollups = groupMapBranches(run.nodes);
  return <section className="wf-section">
    <h2 className="wf-section-h">Node execution</h2>
    {mapRollups.length > 0 && <MapRollups rollups={mapRollups} />}
    {run.nodes.length === 0 ? <div className="ct-empty"><div className="ct-empty-h">No nodes executed yet</div><div className="ct-empty-p">The engine hasn't picked up this run from the outbox yet.</div></div> : (
      <ol className="wf-run-nodes">{run.nodes.map((node) => <RunNodeRow key={`${node.nodeId}:${node.iterationKey}`} node={node} branch={nodeIterationLabel(node)} parallel={concurrent.has(runNodeKey(node))} suppressChildEmbed={node.childRunId === pendingWaitToken} depth={depth} onOpenRun={onOpenRun} />)}</ol>
    )}
  </section>;
}

function CanvasRunDetailView({ runId, setView, onOpenRun }: { runId: string; setView: (view: RunView) => void; onOpenRun?: (runId: string) => void }) {
  const metadata = useWorkflowRunViewMetadata(runId, true);
  const manifests = useNodeManifests();
  const manifestByType = useMemo(() => new Map((manifests.data ?? []).map((manifest) => [manifest.typeKey, manifest])), [manifests.data]);
  return (
    <div className="wf-detail-body">
      <RunViewTabs view="canvas" setView={setView} />
      {metadata.isLoading ? <RunReadLoading /> : metadata.error || !metadata.data ? <BoundedRunReadFailure error={metadata.error} /> : (
        <>
          <BoundedRunStatusNotice status={metadata.data.status} failed={metadata.data.hasError} />
          <BoundedRunCanvas runId={runId} metadata={metadata.data} manifestByType={manifestByType} onOpenRun={onOpenRun} />
        </>
      )}
    </div>
  );
}

/** Changes/Trace/Governed tools need only O(1) run identity; each selected tab owns its independent bounded body reader. */
function IdentityRunDetailView({ runId, view, setView }: { runId: string; view: Exclude<RunView, "activity" | "canvas">; setView: (view: RunView) => void }) {
  const identity = useWorkflowRunIdentity(runId, true);
  return (
    <div className="wf-detail-body">
      <RunViewTabs view={view} setView={setView} />
      {identity.isLoading ? <RunReadLoading /> : identity.error || !identity.data ? <BoundedRunReadFailure error={identity.error} /> : (
        <>
          <BoundedRunStatusNotice status={identity.data.status} />
          {view === "changes" ? <RunTabComingSoon title="Changes" note="The files this run created or modified — per-repo change sets, diffs, and the pull requests it opened." />
            : view === "model-calls" ? <ModelCallsPanel runId={runId} active={isRunActive(identity.data.status)} />
              : view === "governed-tools" ? <GovernedToolsPanel runId={runId} active={isRunActive(identity.data.status)} />
              : <RunTrace runId={runId} active={isRunActive(identity.data.status)} />}
        </>
      )}
    </div>
  );
}

function RunReadLoading() {
  return <div className="ct-empty"><div className="ct-empty-h">Loading run…</div></div>;
}

function BoundedRunReadFailure({ error }: { error: Error | null }) {
  const inaccessible = error === null || error instanceof ApiError && (error.status === 403 || error.status === 404);
  return (
    <div className="cn-banner cn-banner-err" style={{ margin: 0 }}>
      <div className="cn-banner-h">{inaccessible ? "Run not found" : "Couldn’t load bounded run metadata"}</div>
      <div className="cn-banner-p">{inaccessible ? "It may have been removed or you may not have access." : "The prior full-detail response was not used as a fallback."}</div>
    </div>
  );
}

function BoundedRunStatusNotice({ status, failed = status === "Failure" }: { status: WorkflowRunIdentity["status"]; failed?: boolean }) {
  return (
    <>
      {failed && (
        <div className="cn-banner cn-banner-err" style={{ margin: 0 }}>
          <div className="cn-banner-h">Run failed</div>
          <div className="cn-banner-p">Open Activity to read the recorded run-level error.</div>
        </div>
      )}
      {status === "Suspended" && (
        <div className="cn-banner" style={{ margin: 0 }}>
          <div className="cn-banner-h">Run suspended</div>
          <div className="cn-banner-p">Open Activity to inspect the authoritative suspension state and any pending action.</div>
        </div>
      )}
    </>
  );
}

function BoundedRunCanvas({ runId, metadata, manifestByType, onOpenRun }: { runId: string; metadata: WorkflowRunViewMetadata; manifestByType: Map<string, NodeManifestDto>; onOpenRun?: (runId: string) => void }) {
  const canvas = adaptWorkflowRunViewToCanvas(metadata);
  if (canvas === null) return <RunViewAvailabilityNotice label="Execution graph" availability={metadata.topologyAvailability} always />;
  return (
    <>
      <RunViewAvailabilityNotice label="Cell status" availability={metadata.cellsAvailability} />
      <RunViewAvailabilityNotice label="Agent/sub-workflow links" availability={metadata.linksAvailability} />
      <RunCanvas definition={canvas.definition} runNodes={canvas.rows} runStatus={metadata.status} manifestByType={manifestByType} runId={runId} onOpenRun={onOpenRun} />
    </>
  );
}

function RunViewAvailabilityNotice({ label, availability, always = false }: { label: string; availability: WorkflowRunViewAvailability; always?: boolean }) {
  if (!always && availability === "Available") return null;
  const detail = availability === "Truncated" ? "is a trustworthy bounded prefix; more observations exist"
    : availability === "TooLarge" ? "exceeds the safe display bound"
      : availability === "Corrupt" ? "is malformed and was not treated as empty"
        : availability === "Unavailable" ? "was not recorded"
          : "is available";
  return <div className="wf-run-canvas wf-run-canvas-loading" role="status">{label} {detail}.</div>;
}

function RunViewTabs({ view, setView }: { view: RunView; setView: (view: RunView) => void }) {
  return (
    <div className="wf-run-views wf-run-views-inline" role="tablist" aria-label="Run view">
      <button type="button" role="tab" aria-selected={view === "activity"} data-active={view === "activity"} onClick={() => setView("activity")}><Ic.Clock size={13} /> Activity</button>
      <button type="button" role="tab" aria-selected={view === "canvas"} data-active={view === "canvas"} onClick={() => setView("canvas")}><Ic.Workflow size={13} /> Canvas</button>
      <button type="button" role="tab" aria-selected={view === "changes"} data-active={view === "changes"} onClick={() => setView("changes")}><Ic.Branch size={13} /> Changes</button>
      <button type="button" role="tab" aria-selected={view === "model-calls"} data-active={view === "model-calls"} onClick={() => setView("model-calls")}><Ic.Sparkles size={13} /> Model calls</button>
      <button type="button" role="tab" aria-selected={view === "governed-tools"} data-active={view === "governed-tools"} onClick={() => setView("governed-tools")}><Ic.Wrench size={13} /> Governed tools</button>
      <button type="button" role="tab" aria-selected={view === "trace"} data-active={view === "trace"} onClick={() => setView("trace")}><Ic.Code size={13} /> Trace</button>
    </div>
  );
}

/**
 * A collapsed disclosure for the raw detail an agent/supervisor run pushes below its Live-work cards (the run's
 * input/output JSON, the node trace). Lazy: the body only mounts on expand, so a closed fold costs no polling
 * from the agent timelines nested inside the node trace.
 */
function Fold({ title, children }: { title: string; children: ReactNode }) {
  const [open, setOpen] = useState(false);

  return (
    <details className="run-fold" onToggle={(e) => setOpen(e.currentTarget.open)}>
      <summary className="run-fold-summary">{title}</summary>
      {open && <div className="run-fold-body">{children}</div>}
    </details>
  );
}

/**
 * One node row in the execution trace. Extracted from the trace map so it can observe its agent run's
 * LIVE status (via {@link useAgentRun}) and badge accordingly — a hook can't run inside a `.map`.
 */
function RunNodeRow({ node: n, branch, parallel, suppressChildEmbed, depth, onOpenRun }: {
  node: WorkflowRunNodeSummary;
  /** Map-branch badge for this row ("#i", or "#i/#j" nested); "" for a non-map node. */
  branch: string;
  parallel: boolean;
  suppressChildEmbed: boolean;
  depth: number;
  onOpenRun?: (runId: string) => void;
}) {
  // Shares AgentRunTimeline's query (same key) so the badge can reflect the agent's live status while the
  // node is parked — React Query dedupes by agentRunId, so no extra fetch; disabled (no fetch) for a
  // non-agent node, where agentRunId is null.
  const agentRun = useAgentRun(n.agentRunId ?? undefined);
  const parked = isParkedOnLiveAgent(n, agentRun.data?.status);

  return (
    <li className="wf-run-node">
      <div className="wf-run-node-head">
        {/* A flow.subworkflow step carries the child run it spawned: click the id to open
            that run full-page, or expand the card below to inspect it inline. */}
        {n.childRunId && onOpenRun ? (
          <button type="button" className="wf-run-node-id wf-run-node-link" onClick={() => onOpenRun(n.childRunId!)} title="Open the sub-workflow run">
            {n.nodeId}
            <Ic.ArrowOut size={11} />
          </button>
        ) : (
          <span className="wf-run-node-id">{n.nodeId}</span>
        )}
        {/* Iteration badge — which map element (#i, or #i/#j nested) OR which supervisor turn (turn 2 · parked)
            this row belongs to. Lets K identical body-node rows read as K distinct iterations at a glance. */}
        {branch && (
          <span className="wf-run-node-branch" title="Iteration — map element index, or supervisor decision turn">{branch}</span>
        )}
        {/* For an agent.run node, the raw node status is "Suspended" the whole time the agent is actually
            working (the node parks on its AgentRun wait). Surface the agent run's live status instead so the
            row reads as active work, not an idle wait; the engine truth stays on hover. */}
        {parked
          ? <RunStatusBadge status={agentRun.data!.status} title="Workflow node is parked (Suspended) while its agent runs" />
          : <RunStatusBadge status={n.status} />}
        {parallel && (
          <span className="wf-run-node-parallel" title="Ran concurrently with another node (parallel wave)">∥ parallel</span>
        )}
        {n.startedAt && (
          <span className="wf-run-node-time">
            {new Date(n.startedAt).toLocaleTimeString()}
            {n.completedAt && ` → ${new Date(n.completedAt).toLocaleTimeString()}`}
          </span>
        )}
      </div>
      {n.error && <pre className="wf-json wf-json-err">{n.error}</pre>}
      {/* A trigger node consumes nothing (Inputs is genuinely {}), so hide the empty
          block — the entered values surface under Outputs + NORMALIZED PAYLOAD. */}
      {hasContent(n.inputs) && (
        <details className="wf-run-node-io">
          <summary>Inputs</summary>
          <JsonView data={n.inputs} />
        </details>
      )}
      {hasContent(n.outputs) && (
        <details className="wf-run-node-io">
          <summary>Outputs</summary>
          <JsonView data={n.outputs} />
        </details>
      )}
      {/* The child run for a sub-workflow step — a peer disclosure of Inputs/Outputs (same
          marker + indent), collapsed by default so N steps cost no extra polling until
          expanded; the embedded view brings its own resume affordance. Suppressed for the
          node the run is *currently* suspended on: the SuspendedPanel above already embeds
          that same child (open), so showing it here too would double up + double-poll. */}
      {n.childRunId && !suppressChildEmbed && (
        <SubworkflowRunDisclosure childRunId={n.childRunId} depth={depth} onOpenRun={onOpenRun} />
      )}
      {/* An agent.run step: stream its run's live status + event timeline inline, so you watch
          the agent work in real time (and see WHY, not just a static "Suspended"/final status). */}
      {n.agentRunId && <AgentRunTimeline agentRunId={n.agentRunId} />}
      {/* …and, alongside the narrative timeline, the GOVERNED tool-call audit: every side-effecting
          MCP call the agent made, its outcome, and the approval trail — so an operator can see WHAT
          the agent did, not just what it said. */}
      {n.agentRunId && <AgentToolCalls agentRunId={n.agentRunId} />}
      {!n.error && !hasContent(n.inputs) && !hasContent(n.outputs) && !n.childRunId && !n.agentRunId && (
        <div className="wf-run-node-none">No inputs or outputs recorded.</div>
      )}
    </li>
  );
}

/**
 * Per-map element-branch rollup — one chip per flow.map (or per OUTER-pass of a nested map), showing
 * how its fan-out is going: total elements observed, how many finished cleanly (`done`), how many failed.
 * `done` counts ONLY fully-settled clean branches — a branch with a still-running / suspended row sits in
 * `total` but neither `done` nor `failed`, so a live map reads e.g. "1/3 done" while two branches run, not
 * a misleading "3/3". Once the run completes this matches the map node's own `count` / `failed` outputs.
 */
function MapRollups({ rollups }: { rollups: MapRollup[] }) {
  return (
    <div className="wf-map-rollups">
      {rollups.map((m) => (
        <div key={`${m.mapId}:${m.branchIndices.join(",")}`} className="wf-map-rollup" title={`Map "${m.mapId}" fanned out ${m.total} element-branch(es)`}>
          <Ic.Fork size={12} />
          <span className="wf-map-rollup-id">{m.mapId}</span>
          <span className="wf-map-rollup-stat">{m.done}/{m.total} done</span>
          {m.failed > 0 && <span className="wf-map-rollup-failed">{m.failed} failed</span>}
        </div>
      ))}
    </div>
  );
}

/**
 * True when a node is parked (Suspended) on an agent run that is still actively working (Queued/Running) —
 * the case where we badge the row with the agent's live status instead of the bare "Suspended". A terminal
 * agent status means the node is about to resume, so we keep the node's own status until it does.
 */
function isParkedOnLiveAgent(n: WorkflowRunNodeSummary, agentStatus: AgentRunStatus | undefined): boolean {
  return n.status === "Suspended" && !!n.agentRunId && isAgentRunActive(agentStatus);
}

/**
 * An honest placeholder for a run-view tab whose backing projector hasn't shipped yet (Changes, Trace). Keeps the
 * tab visible so the run-detail structure reads as the intended whole, while being explicit that the data is coming
 * — never a fake-empty panel that looks like the run produced nothing.
 */
function RunTabComingSoon({ title, note }: { title: string; note: string }) {
  return (
    <div className="ct-empty run-tab-soon">
      <span className="run-tab-soon-tag">Coming soon</span>
      <div className="ct-empty-h">{title}</div>
      <div className="ct-empty-p">{note}</div>
    </div>
  );
}

/** True when a value is worth a dedicated block — non-null, and not an empty object. */
function hasContent(value: unknown): boolean {
  if (value === null || value === undefined) return false;
  if (typeof value === "object" && !Array.isArray(value)) return Object.keys(value).length > 0;
  return true;
}

/**
 * The resume affordance for a Suspended run. An Approval wait gets approve/reject + an optional
 * comment (posts the decision, then the live poll shows the run continue). A Timer wait just
 * shows when it'll wake. A Callback wait reveals its URL on request. A Subworkflow wait embeds the live
 * child run inline — including ITS resume affordance, so e.g. an approval deep inside the child is
 * operable right here; resolving it completes the child, which auto-resumes this run.
 */
export function SuspendedPanel({ runId, wait, depth = 0, onOpenRun }: { runId: string; wait: WorkflowRunWaitInfo | WorkflowRunPendingWait; depth?: number; onOpenRun?: (runId: string) => void }) {
  const resume = useResumeRun(runId);
  const [comment, setComment] = useState("");

  if (wait.kind === "Subworkflow") {
    // The wait's token is the child run id (engine contract). Embed the child run-detail.
    return <SubworkflowWaitPanel childRunId={wait.token} depth={depth} onOpenRun={onOpenRun} />;
  }

  if (wait.kind === "Approval") {
    const prompt = readPrompt(wait);
    const decide = (approved: boolean) => resume.mutate({ approved, comment: comment.trim() || undefined });

    return (
      <section className="wf-section wf-approval">
        <h2 className="wf-section-h">Waiting for approval</h2>
        {prompt && <div className="wf-approval-prompt">{prompt}</div>}
        {"promptState" in wait && wait.promptState === "Truncated" && <div className="wf-approval-prompt">Prompt truncated to the first 2,048 characters.</div>}
        {"promptState" in wait && wait.promptState === "Invalid" && <div className="wf-approval-prompt">The recorded prompt is invalid and was not displayed.</div>}
        <textarea
          className="wf-form-input wf-approval-comment"
          rows={2}
          placeholder="Comment (optional)"
          value={comment}
          onChange={(e) => setComment(e.target.value)}
          disabled={resume.isPending}
        />
        <div className="wf-approval-actions">
          <button className="btn btn-primary" onClick={() => decide(true)} disabled={resume.isPending}>Approve</button>
          <button className="btn" onClick={() => decide(false)} disabled={resume.isPending}>Reject</button>
        </div>
        {resume.isError && <div className="wf-approval-err">Couldn&apos;t submit — try again.</div>}
      </section>
    );
  }

  if (wait.kind === "Timer") {
    return (
      <section className="wf-section wf-approval">
        <h2 className="wf-section-h">Sleeping</h2>
        <div className="wf-approval-prompt">
          {wait.wakeAt ? `Resumes around ${new Date(wait.wakeAt).toLocaleTimeString()}.` : "Waiting on a timer."}
        </div>
      </section>
    );
  }

  // Keyed by the wait, so a revealed URL never outlives it: when the poll moves to another callback wait while the run
  // stays Suspended (parallel branches, a loop re-parking), the panel starts over instead of showing a dead URL.
  if (wait.kind === "Callback") return <CallbackWaitPanel key={wait.id} runId={runId} waitId={wait.id} projectedToken={wait.token} />;

  if (wait.kind === "BoardCard") return <BoardCardWaitPanel key={wait.id} cardId={wait.token} wakeAt={wait.wakeAt} />;

  return null;
}

/**
 * A BoardCard wait's token is the card id. Fetch the live card detail so operators looking at a
 * Suspended run can see which card (#number, title, status, active lease) the workflow is waiting on.
 */
function BoardCardWaitPanel({ cardId, wakeAt }: { cardId: string; wakeAt?: string | null }) {
  const detail = useBoardCardDetail(cardId);
  const card = detail.data?.card;

  return (
    <section className="wf-section wf-approval">
      <h2 className="wf-section-h">Waiting for board card</h2>
      <div className="wf-approval-prompt">
        {card ? (
          <>
            Card <strong>#{card.cardNumber}</strong> · {card.title} ({statusLabel(card.status)})
            {card.activeLease && (
              <> · leased by <strong>{card.activeLease.agentName ?? card.activeLease.clientInstanceId}</strong></>
            )}
            .
          </>
        ) : detail.isLoading ? (
          "Loading board card…"
        ) : (
          <>Waiting on board card <code>{cardId}</code>.</>
        )}
        {wakeAt && (
          <> Times out around {new Date(wakeAt).toLocaleTimeString()}.</>
        )}
      </div>
    </section>
  );
}

/** The shape every API build mints a callback token in. The placeholder an API sends in a token's place never has it. */
const MINTED_CALLBACK_TOKEN = /^[0-9a-f]{32}$/;

/**
 * The URL an API from before the reveal existed projects: it hands every member the token itself and has no reveal route.
 * Such an API serves this page when the page is deployed first, or when the API alone is rolled back; showing its URL keeps
 * the panel working there as it always had. Every later API sends a placeholder, so this is null.
 */
function projectedCallbackUrl(projectedToken: string): string | null {
  return MINTED_CALLBACK_TOKEN.test(projectedToken) ? new URL(`/api/workflows/callbacks/${projectedToken}`, window.location.origin).toString() : null;
}

/**
 * A Callback wait's URL resumes the run without a session, so no run read carries it: a member who can control runs
 * reveals it on demand (the server logs who did), and everyone else is told who can.
 */
function CallbackWaitPanel({ runId, waitId, projectedToken }: { runId: string; waitId: string; projectedToken: string }) {
  const mayControl = useTeamPermissions().can(TeamPermissions.RunsControl);
  const reveal = useRevealCallbackUrl(runId);
  const [url, setUrl] = useState<string | null>(() => projectedCallbackUrl(projectedToken));

  // A refused reveal renders from reveal.error below, so its rejection needs no handler of its own.
  const show = () => reveal.mutateAsync(waitId).then((revealed) => setUrl(new URL(revealed.path, window.location.origin).toString()), () => undefined);
  const hide = () => { setUrl(null); reveal.reset(); };

  return (
    <section className="wf-section wf-approval">
      <h2 className="wf-section-h">Waiting for callback</h2>
      <div className="wf-approval-prompt">An external system resumes this run by POSTing to its callback URL. Anyone holding the URL can resume the run, so it is shown only on request.</div>
      {url != null ? (
        <div className="wf-callback-row">
          <input className="wf-form-input wf-callback-url" readOnly value={url} onFocus={(e) => e.currentTarget.select()} />
          <button className="btn" onClick={() => navigator.clipboard?.writeText(url)}>Copy</button>
          <button className="btn" onClick={hide}>Hide</button>
        </div>
      ) : mayControl ? (
        <div className="wf-callback-row">
          <button className="btn" disabled={reveal.isPending} onClick={show}><Ic.Eye size={12} /> {reveal.isPending ? "Revealing…" : "Reveal URL"}</button>
        </div>
      ) : (
        <div className="wf-approval-prompt">Only members who can control runs can reveal it.</div>
      )}
      {reveal.error instanceof ApiError && <div className="wf-approval-err">{reveal.error.message}</div>}
    </section>
  );
}

/**
 * The Subworkflow-wait affordance shown at the top of a Suspended run: the child run embedded as the
 * action surface (open by default), so an approval / callback inside the child is operated right here
 * — resolving it completes the child, which the engine's completion hook turns into a resume of THIS
 * run. Distinct from the trace-row disclosure: this is a prominent, default-open action panel.
 */
function SubworkflowWaitPanel({ childRunId, depth, onOpenRun }: { childRunId: string; depth: number; onOpenRun?: (runId: string) => void }) {
  const [open, setOpen] = useState(true);
  const canEmbed = depth < MAX_EMBED_DEPTH;

  return (
    <section className="wf-section wf-approval">
      <button type="button" className="wf-subrun-toggle" onClick={() => setOpen((v) => !v)} aria-expanded={open} disabled={!canEmbed}>
        {canEmbed && (open ? <Ic.ChevronDown size={12} /> : <Ic.ChevronRight size={12} />)}
        <span className="wf-section-h">Running a sub-workflow</span>
      </button>
      <div className="wf-approval-prompt">
        This run is waiting for the sub-workflow below to finish. Acting on it here — e.g. approving —
        resumes this run automatically.
      </div>
      {open && <EmbeddedChildRun childRunId={childRunId} depth={depth} onOpenRun={onOpenRun} />}
    </section>
  );
}

/**
 * A sub-workflow step's child run in the execution trace, rendered as a peer disclosure of the node's
 * Inputs / Outputs (the same `wf-run-node-io` <details>/<summary>, so the marker, indent and label
 * style line up exactly). The embedded run-detail mounts lazily on expand, so N collapsed steps cost
 * zero extra polling until opened.
 */
function SubworkflowRunDisclosure({ childRunId, depth, onOpenRun }: { childRunId: string; depth: number; onOpenRun?: (runId: string) => void }) {
  const [open, setOpen] = useState(false);

  return (
    <details className="wf-run-node-io" onToggle={(e) => setOpen(e.currentTarget.open)}>
      <summary>Sub-workflow run</summary>
      {open && <EmbeddedChildRun childRunId={childRunId} depth={depth} onOpenRun={onOpenRun} />}
    </details>
  );
}

/**
 * The bordered, LIVE child run-detail (recursively a full RunDetailView, so the child brings its own
 * resume affordance). Past MAX_EMBED_DEPTH it stops embedding (each level is a polling fetch) and
 * just names the run id.
 */
function EmbeddedChildRun({ childRunId, depth, onOpenRun }: { childRunId: string; depth: number; onOpenRun?: (runId: string) => void }) {
  if (depth >= MAX_EMBED_DEPTH) {
    return <div className="wf-approval-prompt">Sub-workflow run <code>{childRunId}</code> (nested too deep to embed).</div>;
  }

  return (
    <div className="wf-subrun">
      <RunDetailView runId={childRunId} nested depth={depth + 1} onOpenRun={onOpenRun} />
    </div>
  );
}

/** Pull the approver-facing prompt out of a wait's suspend payload, if present. */
function readPrompt(wait: WorkflowRunWaitInfo | WorkflowRunPendingWait): string {
  if ("promptPrefix" in wait) return wait.promptPrefix ?? "";
  const payload = wait.payload;
  if (payload && typeof payload === "object" && "prompt" in payload) {
    const p = (payload as { prompt?: unknown }).prompt;
    return typeof p === "string" ? p : "";
  }
  return "";
}
