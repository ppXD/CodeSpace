import { Outlet, createFileRoute } from "@tanstack/react-router";
import "@/components/agents/instances/instances.css";

/**
 * Pass-through layout for `/teams/{slug}/agents/*` — the Agents library (reusable personas)
 * and Agent instances routes. Mirrors the workflows layout: TanStack treats this file as the
 * parent of every `agents.*` child, so the children need an Outlet here to render.
 */
export const Route = createFileRoute("/_app/teams/$teamSlug/agents")({
  component: () => <Outlet />,
});
