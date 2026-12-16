import { ChevronRight, Clock, History } from "lucide-react";
import { InstanceLoadState } from "./InstanceLoadState";
import { dispatchText, loadFailure, timeText } from "./instanceStatus";
import type { useInstanceHistory } from "./useInstanceHistory";

const events: Record<string, string> = {
  Claimed: "Claimed",
  StartGranted: "Start granted",
  RunStarted: "Started",
  ProgressReported: "Progress reported",
  MarkedUncertain: "Uncertain",
  ReleasedBeforeStart: "Released before start",
  Delivered: "Delivered",
  Failed: "Failed",
  Cancelled: "Cancelled",
  ForceReleased: "Force released",
};

const statuses = {
  Queued: "Queued",
  Running: "Running",
  Succeeded: "Succeeded",
  Failed: "Failed",
  TimedOut: "Timed out",
  Cancelled: "Cancelled",
  NeedsReview: "Needs review",
};

function eventTone(kind: string): "good" | "danger" | "warn" | "accent" | "muted" {
  if (kind === "Delivered") return "good";
  if (kind === "Failed" || kind === "ForceReleased") return "danger";
  if (kind === "MarkedUncertain" || kind === "Cancelled" || kind === "ReleasedBeforeStart") return "warn";
  if (kind === "RunStarted" || kind === "ProgressReported") return "accent";
  return "muted";
}

export function InstanceHistory({ data }: { data: ReturnType<typeof useInstanceHistory> }) {
  const { history, runs } = data;
  return <section className="ai-card ai-history">
    <div className="ai-card-head">
      <span className="ai-card-title"><History size={15} aria-hidden="true" /><h2>Run history</h2></span>
      {runs.length > 0 && <span className="ai-count-badge">{runs.length}</span>}
    </div>
    {history.isError ? <InstanceLoadState status={loadFailure(history.error)} onRetry={() => history.refetch()} /> : history.isPending ?
      <InstanceLoadState status="loading" /> : <>
      {!runs.length && <p className="ai-empty-inline">No runs yet.</p>}
      {runs.length > 0 && <div className="ai-run-list">
        {runs.map((run, index) => <details key={run.agentRunId} className="ai-run-card" open={index === 0}>
          <summary className="ai-run-summary">
            <span className="ai-run-lead">
              <ChevronRight size={15} className="ai-run-chevron" aria-hidden="true" />
              <strong className="ai-run-name">{run.displayName}</strong>
              <span className="ai-pill-source" data-source={run.sourceKind}>{run.sourceKind === "BoardCard" ? "Board" : run.sourceKind}</span>
              <span className="ai-pill-meta">{run.harness}</span>
            </span>
            <span className="ai-run-meta">
              <span className="ai-run-status" data-status={run.status}>
                <span className="ai-dot" aria-hidden="true" />
                {statuses[run.status]}
              </span>
              <span className="ai-run-dispatch">{dispatchText[run.dispatchState]}</span>
              <time className="ai-run-time"><Clock size={12} aria-hidden="true" />{timeText(run.createdAt)}</time>
            </span>
          </summary>
          <div className="ai-run-body">
            <div className="ai-run-id-row">
              <span className="ai-run-id-label">Run ID</span>
              <code className="ai-run-id-val">{run.agentRunId}</code>
            </div>
            {run.events.length === 0 ? (
              <p className="ai-empty-inline">No lifecycle events recorded yet.</p>
            ) : (
              <ol className="ai-timeline">
                {run.events.map(event => <li key={event.eventSeq} className="ai-tl-item" data-tone={eventTone(event.eventKind)}>
                  <span className="ai-tl-rail" aria-hidden="true">
                    <span className="ai-tl-dot" />
                    <span className="ai-tl-line" />
                  </span>
                  <div className="ai-tl-content">
                    <div className="ai-tl-head">
                      <span className="ai-tl-kind">{events[event.eventKind] ?? event.eventKind}</span>
                      <time className="ai-tl-time">{timeText(event.createdAt)}</time>
                    </div>
                    {event.message && <p className="ai-tl-msg">{event.message}</p>}
                  </div>
                </li>)}
              </ol>
            )}
          </div>
        </details>)}
      </div>}
      {history.hasNextPage && <div className="ai-history-more">
        <button type="button" className="btn" disabled={history.isFetching} onClick={() => history.fetchNextPage()}>Load more runs</button>
      </div>}
    </>}
  </section>;
}
