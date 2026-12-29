import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";

import {
  workflowsApi,
  type CreateWorkflowFromTemplateInput,
  type CreateWorkflowInput,
  type WorkflowDefinition,
} from "@/api/workflows";
import { deriveAgentName } from "@/lib/agentName";

/**
 * Seed definition for blank / describe-a-task workflow creation. Preset templates are
 * served and validated by the backend catalog via GET /api/workflows/templates.
 */

const EMPTY_DEFINITION: WorkflowDefinition = {
  schemaVersion: 1,
  nodes: [
    {
      id: "trigger",
      typeKey: "trigger.pr.opened",
      label: "When PR opened",
      config: {},
      inputs: {},
      position: { x: 80, y: 80 },
    },
    {
      id: "end",
      typeKey: "builtin.terminal",
      label: "Done",
      config: {},
      inputs: {},
      position: { x: 80, y: 260 },
    },
  ],
  edges: [{ from: "trigger", to: "end" }],
};

export const WORKFLOW_TEMPLATES_KEY = ["workflow-templates"] as const;

export function useWorkflowTemplates() {
  return useQuery({
    queryKey: WORKFLOW_TEMPLATES_KEY,
    queryFn: () => workflowsApi.listTemplates(),
  });
}

export function useCreateEmptyWorkflow() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: () => {
      const input: CreateWorkflowInput = {
        name: "Untitled workflow",
        description: null,
        enabled: false,
        definition: EMPTY_DEFINITION,
        activations: [],
      };
      return workflowsApi.create(input);
    },
    onSuccess: () => qc.invalidateQueries({ queryKey: ["workflows"] }),
  });
}

/** Create a workflow from a free-text task description (the "Describe a task" on-ramp). */
export function useCreateWorkflowFromTask() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (task: string) => {
      const trimmed = task.trim();
      const input: CreateWorkflowInput = {
        name: deriveAgentName(task),
        description: trimmed === "" ? null : trimmed,
        enabled: false,
        definition: EMPTY_DEFINITION,
        activations: [],
      };
      return workflowsApi.create(input);
    },
    onSuccess: () => qc.invalidateQueries({ queryKey: ["workflows"] }),
  });
}

/** Instantiate a backend-managed workflow template and invalidate the workflows list cache. */
export function useCreateWorkflowFromTemplate() {
  const qc = useQueryClient();
  return useMutation({
    mutationFn: (input: CreateWorkflowFromTemplateInput) => workflowsApi.createFromTemplate(input),
    onSuccess: () => qc.invalidateQueries({ queryKey: ["workflows"] }),
  });
}
