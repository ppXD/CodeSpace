import { expect, it } from "vitest";
import { validateInstanceSearch } from "./instanceSearch";
import { dispatchText, formatInstanceStatus } from "./instanceStatus";

const online = { connectionStatus: "Online", lifecycleStatus: "Active", acceptanceStatus: "Manual", autoAcceptEnabled: false } as const;

it("no_observation_is_not_offline", () => {
  expect(formatInstanceStatus({ ...online, connectionStatus: "NeverConnected" })).toBe("Never connected");
  expect(formatInstanceStatus({ ...online, connectionStatus: "Offline" })).toBe("Offline");
});

it("disabling_auto_keeps_online", () => {
  expect(formatInstanceStatus(online)).toBe("Online · Manual");
  expect(formatInstanceStatus({ ...online, autoAcceptEnabled: true, acceptanceStatus: "Auto" })).toBe("Online · Auto-accept");
});

it("暂停和撤销不改变连接判断", () => {
  expect(formatInstanceStatus({ ...online, lifecycleStatus: "Paused" })).toBe("Online · Paused");
  expect(formatInstanceStatus({ ...online, lifecycleStatus: "Revoked" })).toBe("Online · Revoked");
});

it("占用和待确认优先于接单偏好，启动许可不代表启动", () => {
  expect(formatInstanceStatus({ ...online, acceptanceStatus: "Busy" })).toBe("Online · Busy");
  expect(formatInstanceStatus({ ...online, acceptanceStatus: "Uncertain" })).toBe("Online · Uncertain");
  expect(dispatchText.StartGranted).not.toBe(dispatchText.Started);
});

it("非法筛选与游标不进入路由搜索条件", () => {
  expect(validateInstanceSearch({ agentHostType: "client", os: "unknown", connectionStatus: "toString", cursor: "old", q: "q" }))
    .toEqual({ agentHostType: "client" });
});
