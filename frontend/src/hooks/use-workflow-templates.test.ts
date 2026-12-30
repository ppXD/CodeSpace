import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act, renderHook, waitFor } from "@testing-library/react";
import { createElement, type ReactNode } from "react";
import { beforeEach, describe, expect, it, vi } from "vitest";

const { listTemplatesMock, createFromTemplateMock } = vi.hoisted(() => ({
  listTemplatesMock: vi.fn(),
  createFromTemplateMock: vi.fn(),
}));

vi.mock("@/api/workflows", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/api/workflows")>();
  return {
    ...actual,
    workflowsApi: {
      ...actual.workflowsApi,
      listTemplates: listTemplatesMock,
      createFromTemplate: createFromTemplateMock,
    },
  };
});

import type { CreateWorkflowFromTemplateInput, WorkflowTemplateDto } from "@/api/workflows";
import { useCreateWorkflowFromTemplate, useWorkflowTemplates } from "./use-workflow-templates";

const SAMPLE_TEMPLATES: WorkflowTemplateDto[] = [
  {
    id: "ai-pr-review",
    name: "AI PR Review",
    description: "Review PRs with AI.",
    requiresSetup: true,
    sourceModes: [],
    defaultEnabled: false,
    configSchema: { type: "object", properties: {} },
  },
  {
    id: "requirement-to-pr-single",
    name: "需求交付到 PR（单项目）",
    description: "从需求到 PR 的单项目闭环。",
    requiresSetup: true,
    sourceModes: ["manual", "external"],
    defaultEnabled: false,
    configSchema: { type: "object", required: ["boardId"], properties: { boardId: { type: "string" } } },
  },
];

function createWrapper(qc: QueryClient) {
  return ({ children }: { children: ReactNode }) =>
    createElement(QueryClientProvider, { client: qc }, children);
}

describe("use-workflow-templates", () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it("fetches workflow templates from GET /api/workflows/templates", async () => {
    listTemplatesMock.mockResolvedValueOnce(SAMPLE_TEMPLATES);
    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });

    const { result } = renderHook(() => useWorkflowTemplates(), { wrapper: createWrapper(qc) });

    await waitFor(() => expect(result.current.isSuccess).toBe(true));
    expect(listTemplatesMock).toHaveBeenCalledTimes(1);
    expect(result.current.data).toEqual(SAMPLE_TEMPLATES);
  });

  it("calls POST /api/workflows/from-template and invalidates ['workflows'] cache on success", async () => {
    createFromTemplateMock.mockResolvedValueOnce({
      id: "wf-123",
      slug: "req-to-pr",
      name: "Req to PR",
      enabled: false,
      externalTriggerSamplePayload: { title: "Demo", description: "Body", sourceId: "req-1" },
    });

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const invalidateSpy = vi.spyOn(qc, "invalidateQueries");
    const { result } = renderHook(() => useCreateWorkflowFromTemplate(), { wrapper: createWrapper(qc) });

    const input: CreateWorkflowFromTemplateInput = {
      templateId: "requirement-to-pr-single",
      sourceMode: "external",
      boardId: "board-1",
      projectId: "proj-1",
      repositoryId: "repo-1",
      dispatchMode: "Builtin",
      agentDefinitionId: "agent-1",
      bindSourceUrl: true,
      enableOnCreate: false,
    };

    let created: unknown;
    await act(async () => {
      created = await result.current.mutateAsync(input);
    });

    expect(createFromTemplateMock).toHaveBeenCalledWith(input);
    expect(created).toMatchObject({ id: "wf-123", slug: "req-to-pr" });
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: ["workflows"] });
  });
});
