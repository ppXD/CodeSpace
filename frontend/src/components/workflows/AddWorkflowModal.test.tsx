import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import type { ReactNode } from "react";
import { beforeEach, describe, expect, it, vi } from "vitest";

import type { WorkflowTemplateDto } from "@/api/workflows";

vi.mock("@/hooks/use-boards", () => ({
  useBoardGroups: () => ({
    data: [{ id: "group-1", name: "Engineering", boardCount: 1 }],
    isLoading: false,
  }),
  useBoards: () => ({
    data: [{ id: "board-1", groupId: "group-1", groupName: "Engineering", name: "Delivery", projectId: "proj-1" }],
    isLoading: false,
  }),
}));

vi.mock("@/hooks/use-projects", () => ({
  useProjects: () => ({
    data: [
      { id: "proj-1", name: "Solar", slug: "solar" },
      { id: "proj-2", name: "Core", slug: "core" },
    ],
    isLoading: false,
  }),
}));

vi.mock("@/hooks/use-repositories", () => ({
  useRepositories: () => ({
    data: [
      { id: "repo-1", fullPath: "acme/solar-web", defaultBranch: "main", projects: [{ id: "proj-1", name: "Solar" }] },
      { id: "repo-2", fullPath: "acme/core-api", defaultBranch: "main", projects: [{ id: "proj-2", name: "Core" }] },
    ],
    isLoading: false,
  }),
}));

vi.mock("@/hooks/use-team-members", () => ({
  useTeamMembers: () => ({
    data: [{ userId: "user-1", name: "Alice", email: "alice@example.com", isBot: false }],
    isLoading: false,
  }),
}));

vi.mock("@/hooks/use-agents", () => ({
  useAgentDefinitions: () => ({
    data: [{ id: "agent-1", name: "Coder Bot", slug: "coder-bot" }],
    isLoading: false,
  }),
}));

vi.mock("@/api/agentInstances", () => ({
  agentInstancesApi: {
    listInstances: vi.fn().mockResolvedValue({
      items: [{ id: "inst-1", displayName: "Mac Mini", lifecycleStatus: "Active" }],
      nextCursor: null,
    }),
  },
}));

import { AddWorkflowModal } from "./AddWorkflowModal";

const TEMPLATES: WorkflowTemplateDto[] = [
  {
    id: "ai-pr-review",
    name: "AI PR Review",
    description: "AI review then an approval gate.",
    requiresSetup: true,
    sourceModes: [],
    defaultEnabled: false,
    configSchema: { type: "object", properties: {} },
  },
  {
    id: "requirement-to-pr-single",
    name: "需求交付到 PR（单项目）",
    description: "从手动输入或 External API 接收需求并完成开 PR 闭环。",
    requiresSetup: true,
    sourceModes: ["manual", "external"],
    defaultEnabled: false,
    configSchema: {
      type: "object",
      properties: {
        name: { type: "string" },
        sourceMode: { type: "string", enum: ["manual", "external"] },
        boardId: { type: "string" },
        projectId: { type: "string" },
        repositoryId: { type: "string" },
        dispatchMode: { type: "string", enum: ["Member", "Instance", "Builtin"] },
      },
      required: ["boardId"],
    },
  },
];

function renderModal(over: Partial<Parameters<typeof AddWorkflowModal>[0]> = {}) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const props = {
    templates: TEMPLATES,
    pending: false,
    onBlank: vi.fn(),
    onTask: vi.fn(),
    onTemplate: vi.fn(),
    onClose: vi.fn(),
    ...over,
  };
  const wrapper = ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={qc}>{children}</QueryClientProvider>
  );
  render(<AddWorkflowModal {...props} />, { wrapper });
  return props;
}

function selectSearchOption(input: HTMLElement, optionText: RegExp | string) {
  fireEvent.focus(input);
  fireEvent.mouseDown(screen.getByRole("option", { name: optionText }));
}

describe("AddWorkflowModal", () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it("opens on the three on-ramps — neither templates nor the task field shown yet", () => {
    renderModal();
    expect(screen.getByRole("button", { name: /Describe a task/ })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Blank/ })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /Template/ })).toBeInTheDocument();
    expect(screen.queryByText("AI PR Review")).toBeNull();
    expect(screen.queryByRole("textbox")).toBeNull();
  });

  it("Blank calls onBlank", () => {
    const { onBlank } = renderModal();
    fireEvent.click(screen.getByRole("button", { name: /Blank/ }));
    expect(onBlank).toHaveBeenCalledTimes(1);
  });

  it("Describe a task reveals the textarea; Create is disabled until text is entered, then calls onTask", () => {
    const { onTask } = renderModal();
    fireEvent.click(screen.getByRole("button", { name: /Describe a task/ }));

    const field = screen.getByRole("textbox");
    const create = screen.getByRole("button", { name: /Create workflow/ });
    expect(create).toBeDisabled();

    fireEvent.change(field, { target: { value: "Triage incoming bugs" } });
    expect(create).not.toBeDisabled();

    fireEvent.click(create);
    expect(onTask).toHaveBeenCalledWith("Triage incoming bugs");
  });

  it("Create stays disabled for whitespace-only input", () => {
    const { onTask } = renderModal();
    fireEvent.click(screen.getByRole("button", { name: /Describe a task/ }));
    fireEvent.change(screen.getByRole("textbox"), { target: { value: "   " } });

    expect(screen.getByRole("button", { name: /Create workflow/ })).toBeDisabled();
    expect(onTask).not.toHaveBeenCalled();
  });

  it("simple template without configSchema fields calls onTemplate immediately with templateId", () => {
    const { onTemplate } = renderModal();
    fireEvent.click(screen.getByRole("button", { name: /Template/ }));
    fireEvent.click(screen.getByRole("button", { name: /AI PR Review/ }));

    expect(onTemplate).toHaveBeenCalledWith({ templateId: "ai-pr-review" });
  });

  it("configurable template enters setup step, toggles manual/external with sample JSON, and disables submit without board", async () => {
    const onTemplate = vi.fn().mockResolvedValue({
      id: "wf-1",
      slug: "req-pr",
      name: "需求交付到 PR",
      enabled: false,
      externalTriggerSamplePayload: { title: "Demo", description: "Desc", sourceId: "req-1" },
    });
    renderModal({ onTemplate });

    fireEvent.click(screen.getByRole("button", { name: /Template/ }));
    fireEvent.click(screen.getByRole("button", { name: /需求交付到 PR/ }));

    // Submit stays disabled until a board is chosen
    const submit = screen.getByRole("button", { name: /Create workflow/ });
    expect(submit).toBeDisabled();

    // Starts on manual — no external sample JSON yet
    expect(screen.queryByTestId("external-sample-json")).toBeNull();

    // Toggle to external — shows sample JSON envelope
    fireEvent.click(screen.getByRole("button", { name: /External API/i }));
    expect(screen.getByTestId("external-sample-json").textContent).toContain('"sourceId"');
    expect(submit).toBeDisabled();

    // Pick board, project, repository, and dispatch mode
    selectSearchOption(screen.getByLabelText("Board"), /Engineering \/ Delivery/);
    expect(submit).not.toBeDisabled();

    selectSearchOption(screen.getByLabelText("Project"), /Solar/);
    selectSearchOption(screen.getByLabelText("Repository"), /acme\/solar-web/);

    fireEvent.click(screen.getByRole("button", { name: /^Builtin$/i }));
    // Submit disabled until agent definition is chosen
    expect(submit).toBeDisabled();
    selectSearchOption(screen.getByLabelText("Built-in agent"), /Coder Bot/);
    expect(submit).not.toBeDisabled();

    fireEvent.click(submit);

    await waitFor(() => {
      expect(onTemplate).toHaveBeenCalledWith({
        templateId: "requirement-to-pr-single",
        sourceMode: "external",
        boardId: "board-1",
        projectId: "proj-1",
        repositoryId: "repo-1",
        dispatchMode: "Builtin",
        agentDefinitionId: "agent-1",
        bindSourceUrl: false,
        enableOnCreate: false,
      });
    });

    // External mode shows created confirmation with sample JSON and trigger endpoint hint
    expect(await screen.findByText(/Workflow created/i)).toBeInTheDocument();
    expect(screen.getByText(/external-triggers/i)).toBeInTheDocument();
  });

  it("Back navigates from configure → templates → choose and Escape closes", () => {
    const { onClose } = renderModal();
    fireEvent.click(screen.getByRole("button", { name: /Template/ }));
    fireEvent.click(screen.getByRole("button", { name: /需求交付到 PR/ }));

    fireEvent.click(screen.getByRole("button", { name: /Back/ }));
    expect(screen.getByText("AI PR Review")).toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: /Back/ }));
    expect(screen.getByRole("button", { name: /Blank/ })).toBeInTheDocument();

    fireEvent.keyDown(window, { key: "Escape" });
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it("catches rejected promises for simple templates and displays error inline", async () => {
    const onTemplate = vi.fn().mockRejectedValueOnce(new Error("模板实例化失败"));
    renderModal({ onTemplate });

    fireEvent.click(screen.getByRole("button", { name: /Template/ }));
    fireEvent.click(screen.getByRole("button", { name: /AI PR Review/ }));

    expect(await screen.findByText("模板实例化失败")).toBeInTheDocument();
  });

  it("calls onClearError when navigating back or picking another template", () => {
    const onClearError = vi.fn();
    renderModal({ error: "Stale error", onClearError });

    expect(screen.getByText("Stale error")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: /Template/ }));
    fireEvent.click(screen.getByRole("button", { name: /需求交付到 PR/ }));
    expect(onClearError).toHaveBeenCalledTimes(1);

    fireEvent.click(screen.getByRole("button", { name: /Back/ }));
    expect(onClearError).toHaveBeenCalledTimes(2);
  });
});
