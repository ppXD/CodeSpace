import { createFileRoute, Link } from "@tanstack/react-router";
import { ArrowLeft, RefreshCw } from "lucide-react";

import { isAgentRunActive } from "@/api/agents";
import { ApiError } from "@/api/request";
import { AgentRunTimeline } from "@/components/workflows/AgentRunTimeline";
import { AgentToolCalls } from "@/components/workflows/AgentToolCalls";
import { useAgentRun } from "@/hooks/use-agents";
import { resolveTeamByUrlSlug, useMe } from "@/hooks/use-me";

export const Route = createFileRoute("/_app/teams/$teamSlug/agents/runs/$runId")({
  component: AgentRunDetailPage,
});

function AgentRunDetailPage() {
  const { teamSlug, runId } = Route.useParams();
  const run = useAgentRun(runId);
  const team = resolveTeamByUrlSlug(useMe().data?.teams ?? [], teamSlug);
  const teamLabel = team?.name ?? teamSlug;

  const error = run.error;
  const forbidden = error instanceof ApiError && error.status === 403;
  const notFound = error instanceof ApiError && error.status === 404;
  const active = isAgentRunActive(run.data?.status);

  return (
    <section className="ct ai-instances">
      <div className="ct-head">
        <div className="ct-crumbs">
          <Link className="crumb-link" to="/teams/$teamSlug/agents" params={{ teamSlug }}>
            <ArrowLeft size={14} /> Back to agents
          </Link>
        </div>
        <div className="ct-title-row">
          <h1 className="ct-title">Agent run details</h1>
          <div className="ct-actions">
            <button
              type="button"
              className="btn btn-icon"
              aria-label="Refresh agent run"
              title="Refresh agent run"
              disabled={run.isFetching}
              onClick={() => void run.refetch()}
            >
              <RefreshCw size={14} className={run.isFetching ? "ai-spin" : undefined} aria-hidden="true" />
            </button>
          </div>
        </div>
      </div>

      <div className="ct-body">
        <div className="ai-card" style={{ padding: 16 }}>
          <div className="brd-dispatch-fact brd-dispatch-fact-full" style={{ marginBottom: 12 }}>
            <span className="brd-dispatch-fact-k">Agent run</span>
            <span className="brd-dispatch-fact-v brd-dispatch-run-row">
              <code className="brd-run-id-code" title={runId}>{runId}</code>
            </span>
          </div>
          <p style={{ margin: "0 0 12px", fontSize: 12, color: "var(--muted)" }}>
            This is a single agent execution run in {teamLabel}. Workflow run numbers are separate and open from the
            team Runs page.
          </p>

          {run.isLoading && <div style={{ color: "var(--muted)" }}>Loading agent run…</div>}

          {error && (
            <div className="cn-banner cn-banner-err" role="alert">
              <div className="cn-banner-h">
                {forbidden
                  ? "You don't have permission to view this agent run"
                  : notFound
                    ? "Agent run not found"
                    : "Couldn't load agent run"}
              </div>
              <div className="cn-banner-p">
                {forbidden
                  ? `Agent run ${runId} in team ${teamLabel} requires permission to read agent runs. Ask a team owner or admin for access.`
                  : notFound
                    ? `Agent run ${runId} was not found in team ${teamLabel}, or you don't have permission to view it.`
                    : error instanceof ApiError
                      ? error.message
                      : "Something went wrong. Please try again."}
              </div>
              {!forbidden && !notFound && (
                <div style={{ marginTop: 8 }}>
                  <button type="button" className="btn" onClick={() => void run.refetch()}>Retry</button>
                </div>
              )}
            </div>
          )}

          {run.data && (
            <>
              <div className="brd-meta-grid" style={{ marginBottom: 12 }}>
                <div className="brd-meta-item">
                  <span className="brd-meta-label">Status</span>
                  <span className="brd-meta-val">
                    {run.data.status}
                    {active ? " · live" : ""}
                  </span>
                </div>
                <div className="brd-meta-item">
                  <span className="brd-meta-label">Harness</span>
                  <span className="brd-meta-val">{run.data.harness || "—"}</span>
                </div>
                <div className="brd-meta-item">
                  <span className="brd-meta-label">Started</span>
                  <span className="brd-meta-val">{run.data.startedAt ?? "—"}</span>
                </div>
                <div className="brd-meta-item">
                  <span className="brd-meta-label">Completed</span>
                  <span className="brd-meta-val">{run.data.completedAt ?? "—"}</span>
                </div>
              </div>
              {run.data.goal && (
                <div style={{ marginBottom: 12 }}>
                  <div className="brd-sec-title">Goal</div>
                  <div className="brd-section-card">{run.data.goal}</div>
                </div>
              )}
              <AgentRunTimeline agentRunId={runId} />
              <div style={{ marginTop: 12 }}>
                <AgentToolCalls agentRunId={runId} />
              </div>
            </>
          )}
        </div>
      </div>
    </section>
  );
}
