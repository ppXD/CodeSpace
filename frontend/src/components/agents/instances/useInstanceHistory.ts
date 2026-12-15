import { useInfiniteQuery } from "@tanstack/react-query";
import { agentInstancesApi as api } from "@/api/agentInstances";

export function useInstanceHistory(teamSlug: string, instanceId: string) {
  const history = useInfiniteQuery({
    queryKey: ["agent-instances", teamSlug, "history", instanceId], initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam, signal }) => api.getInstanceRuns(instanceId, pageParam, signal),
    getNextPageParam: page => page.nextCursor ?? undefined, retry: false,
    refetchInterval: query => {
      if (query.state.error) return false;
      const pages = query.state.data?.pages ?? [];
      return pages.some(page => page.items.some(row => row.dispatchState !== "Settled")) ? 4000 : false;
    },
  });
  const runs = Array.from(new Map(history.data?.pages.flatMap(p => p.items.map(run => [run.agentRunId, run] as const))).values());
  return { history, runs };
}
