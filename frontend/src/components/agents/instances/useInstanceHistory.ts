import { useInfiniteQuery } from "@tanstack/react-query";
import { useEffect, useState } from "react";
import { agentInstancesApi as api, type AgentInstanceTrialResult } from "@/api/agentInstances";

export function useInstanceHistory(teamSlug: string, instanceId: string, trial?: AgentInstanceTrialResult) {
  const [expiredRunId, setExpiredRunId] = useState<string>();
  const pendingRunId = trial?.dispatchState === "Settled" ? undefined : trial?.agentRunId;
  useEffect(() => {
    if (!pendingRunId) return;
    const timer = window.setTimeout(() => setExpiredRunId(pendingRunId), 60_000);
    return () => window.clearTimeout(timer);
  }, [pendingRunId]);
  const expired = !!pendingRunId && expiredRunId === pendingRunId;
  const history = useInfiniteQuery({
    queryKey: ["agent-instances", teamSlug, "history", instanceId], initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam, signal }) => api.getInstanceRuns(instanceId, pageParam, signal),
    getNextPageParam: page => page.nextCursor ?? undefined, retry: false,
    refetchInterval: query => {
      if (query.state.error) return false;
      const pages = query.state.data?.pages ?? [];
      if (pages.some(page => page.items.some(row => row.sourceKind === "Trial" && row.dispatchState !== "Settled"))) return 4000;
      // 受理响应可能先于首个包含该任务的历史快照到达。
      const awaitingHistory = pendingRunId && !expired &&
        !pages.some(page => page.items.some(row => row.agentRunId === pendingRunId));
      return awaitingHistory ? 4000 : false;
    },
  });
  const runs = Array.from(new Map(history.data?.pages.flatMap(p => p.items.map(run => [run.agentRunId, run] as const))).values());
  const current = history.isError ? undefined : runs.find(run => run.agentRunId === trial?.agentRunId);
  return { history, runs, timedOut: expired && !current && !history.isError, state: current?.dispatchState ?? trial?.dispatchState };
}
