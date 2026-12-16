import { describe, expect, it } from "vitest";

import type { NodeManifestDto } from "@/api/workflows";
import { buildPaletteGroups } from "./_app.teams.$teamSlug.workflows.$workflowSlug.index";

function manifest(overrides: Partial<NodeManifestDto> & Pick<NodeManifestDto, "typeKey" | "displayName" | "category">): NodeManifestDto {
  return {
    kind: "Regular",
    iconKey: null,
    description: null,
    configSchema: null,
    inputSchema: null,
    outputSchema: null,
    isSideEffecting: false,
    canSuspend: false,
    alwaysRequiresApproval: false,
    isManual: false,
    ...overrides,
  };
}

describe("buildPaletteGroups", () => {
  const sampleManifests: NodeManifestDto[] = [
    manifest({ typeKey: "board.create_card", displayName: "Create card", category: "Board", isSideEffecting: true }),
    manifest({ typeKey: "board.wait_card", displayName: "Wait for card", category: "Board", canSuspend: true }),
    manifest({ typeKey: "git.open_pr", displayName: "Open pull request", category: "Git", isSideEffecting: true }),
    manifest({ typeKey: "flow.loop_start", displayName: "Start", category: "Logic" }),
  ];

  it("includes AI Board nodes under the AI Board palette group", () => {
    const groups = buildPaletteGroups(sampleManifests, "");
    const boardGroup = groups.find((g) => g.tone === "board");

    expect(boardGroup).toBeDefined();
    expect(boardGroup?.label).toBe("AI Board");
    expect(boardGroup?.items.map((m) => m.typeKey)).toEqual(["board.create_card", "board.wait_card"]);
  });

  it("matches all AI Board nodes when searching by group label, category, or node name", () => {
    expect(buildPaletteGroups(sampleManifests, "ai board").flatMap((g) => g.items.map((m) => m.typeKey)))
      .toEqual(["board.create_card", "board.wait_card"]);

    expect(buildPaletteGroups(sampleManifests, "wait for card").flatMap((g) => g.items.map((m) => m.typeKey)))
      .toEqual(["board.wait_card"]);
  });

  it("still hides internal container body-start markers", () => {
    const keys = buildPaletteGroups(sampleManifests, "").flatMap((g) => g.items.map((m) => m.typeKey));
    expect(keys).not.toContain("flow.loop_start");
  });
});
