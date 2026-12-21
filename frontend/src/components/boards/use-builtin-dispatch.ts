import { useState } from "react";

import type { BoardCardDto, DispatchBoardCardInput } from "@/api/boards";
import { useAgentDefinitions } from "@/hooks/use-agents";

type BuiltinInput = Pick<DispatchBoardCardInput, "agentDefinitionId" | "harness" | "model">;

export function useBuiltinDispatch(card: BoardCardDto, enabled: boolean) {
  const [agentDefinitionId, setAgentDefinitionId] = useState(() =>
    card.dispatchMode === "Builtin" ? card.agentDefinitionId ?? "" : "",
  );
  const [source, setSource] = useState<"Custom" | "Team agent">(agentDefinitionId ? "Team agent" : "Custom");
  const [harness, setHarness] = useState("");
  const [model, setModel] = useState("");
  const agents = useAgentDefinitions({ teamId: card.teamId, enabled: enabled && source === "Team agent" });
  const verified = Boolean(agentDefinitionId) && agents.isSuccess && agents.fetchStatus === "idle"
    && agents.data.some((agent) => agent.id === agentDefinitionId);

  let input: BuiltinInput | null = {};
  if (enabled && source === "Team agent") {
    input = verified ? { agentDefinitionId } : null;
  } else if (enabled) {
    if (harness.trim()) input.harness = harness.trim();
    if (model.trim()) input.model = model.trim();
  }

  return {
    input, source, setSource, agents, verified, agentDefinitionId, setAgentDefinitionId,
    harness, setHarness, model, setModel,
  };
}
