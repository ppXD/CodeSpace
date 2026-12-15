import { InstanceLoadState } from "./InstanceLoadState";
import { dispatchText, loadFailure, timeText } from "./instanceStatus";
import type { useInstanceHistory } from "./useInstanceHistory";

const events: Record<string, string> = {
  Claimed: "Claimed", StartGranted: "Start granted", RunStarted: "Started", ProgressReported: "Progress reported", MarkedUncertain: "Uncertain",
  ReleasedBeforeStart: "Released before start", Delivered: "Delivered", Failed: "Failed", Cancelled: "Cancelled", ForceReleased: "Force released",
};
const statuses = { Queued: "Queued", Running: "Running", Succeeded: "Succeeded", Failed: "Failed", TimedOut: "Timed out", Cancelled: "Cancelled", NeedsReview: "Needs review" };

export function InstanceHistory({ data }: { data: ReturnType<typeof useInstanceHistory> }) {
  const { history, runs } = data;
  return <section className="ai-section">
    <h2>Run history</h2>
    {history.isError ? <InstanceLoadState status={loadFailure(history.error)} onRetry={() => history.refetch()}/> : history.isPending ?
      <InstanceLoadState status="loading"/> : <>
      {!runs.length && <p>No runs yet.</p>}
      {runs.map(run => <details key={run.agentRunId} className="ai-run">
        <summary><strong>{run.displayName}</strong> · {run.sourceKind === "BoardCard" ? "Board" : run.sourceKind} · {run.harness} · {statuses[run.status]} · {dispatchText[run.dispatchState]} <time>{timeText(run.createdAt)}</time></summary>
        <small>Run ID: {run.agentRunId}</small>
        <ol>{run.events.map(event => <li key={event.eventSeq}><time>{timeText(event.createdAt)}</time> {events[event.eventKind] ?? event.eventKind}</li>)}</ol>
      </details>)}
      {history.hasNextPage && <button className="btn" disabled={history.isFetching} onClick={() => history.fetchNextPage()}>Load more runs</button>}
    </>}
  </section>;
}
