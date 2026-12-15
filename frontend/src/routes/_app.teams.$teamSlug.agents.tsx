import { Outlet, createFileRoute } from "@tanstack/react-router";
import { AgentTabMemory } from "@/components/agents/instances/AgentSectionTabs";
import "@/components/agents/instances/instances.css";

/**
 * Pass-through layout for `/teams/{slug}/agents/*` — the Agents library (reusable personas).
 * Mirrors the workflows layout: TanStack treats this file as the parent of every `agents.*`
 * child, so the index (and later detail) children need an Outlet here to render.
 */
export const Route = createFileRoute("/_app/teams/$teamSlug/agents")({
  component: function AgentLayout() {
    const { teamSlug } = Route.useParams();
    return <AgentTabMemory key={teamSlug}><Outlet /></AgentTabMemory>;
  },
});
