# Agent Note: 外部执行端多角色元数据与成员派工路由约束

Status: implemented

## Problem

一个用户的单个 MetisWork Host 需要在 CodeSpace 上表现为多个具备不同角色描述、Skill 与 MCP 能力的执行端 Agent。现有 `agent_instance` 表的 `ck_agent_instance_client_identity` 约束强制 `client` 实例的 `display_name IS NULL`，且缺少角色描述、设备归组标识、非敏感能力摘要与 `Member` 派工防抢单约束；`AgentRunService.CreateExternalAsync` 生成快照时也会忽略 `client` 实例的自定义名称。

## Decision

将本机每个自定义 Agent Profile 映射为一条独立的 `AgentInstance`（沿用 `ux_agent_instance_client_binding` 唯一索引，以不同 `binding_key` 区分；默认 Profile 沿用原 `binding_key`，新增 Profile 使用 `<deviceBindingKey>:<profileId>`），并通过新迁移 `0268_agent_instance_profile_metadata.sql` 在 `agent_instance` 上扩展多角色元数据：

- 放开 `ck_agent_instance_client_identity` 对 `client` 实例 `display_name IS NULL` 的限制，改为 `display_name IS NULL OR btrim(display_name) <> ''`；未填写时投影与运行快照仍回退到 `用户名·HostAppName`。
- 新增可选列 `description`（`VARCHAR(500)`，非空时禁止纯空白）、`host_device_key`（`VARCHAR(128)`，非空时禁止纯空白，建部分索引 `ix_agent_instance_team_device` 用于按设备归组展示）、`require_label_match`（`BOOLEAN NOT NULL DEFAULT FALSE`）以及 `profile_summary_jsonb`（`JSONB NOT NULL DEFAULT '{}'::jsonb`，仅保存 `skillNames` 与 `mcpServerNames` 两个去重字符串数组）。
- `profile_summary_jsonb` 只存非敏感能力名称摘要，不得包含本机仓库路径、MCP 启动命令/参数/环境变量、凭据或密钥。`AgentInstanceProfileMetadata` 统一负责文本裁剪、长度/NUL 校验、能力摘要输入上限（`MaxCapabilityInputItems`）、去重、无序集合判等与序列化/解析，避免重排同集合引发无效 `Version` 递增。
- `RegisterAgentInstanceCommand` 仅在首次创建实例时写入上述元数据；命中已有未撤销绑定时返回 `Existing`、不覆盖已存元数据。后续更新与清空统一走 `ChangeAgentInstanceStateCommand`（`PATCH /api/agent-instances/{id}/settings`），对可空文本字段采用三态语义：`null` 保持不变，空串或纯空白清空为 `null`，非空写入裁剪后的值；`capabilitiesSummary` 为 `null` 时保持不变，传入对象时整体替换。
- `AgentInstanceProjection` 与 `AgentInstanceDto` 返回 `description`、`hostDeviceKey`、`capabilitiesSummary`（为空时省略）以及 `requireLabelMatch`；`AgentInstanceProjection` 与 `AgentRunService.CreateExternalAsync` 共用 `AgentInstanceProfileMetadata.ResolveDisplayName`（空白时 `client` 回退 `用户名·HostAppName`、`cloud` 回退 `云端执行端`）。
- `BoardDispatchEligibility.Evaluate` 仅在 `Member` 模式且卡片无标签时检查 `instance.RequireLabelMatch`：若为 `true` 则返回 `LabelMismatch`，避免无标签卡片被专职角色抢单。卡片带标签时仍按原有标签子集规则校验；显式 `Instance` 派工不受 `RequireLabelMatch` 限制。
- WS v1 的 `Authenticate` 与 `Heartbeat` 支持可选 `deviceLabel`（经 `AgentInstanceProfileMetadata.TryNormalizeDeviceLabel` 校验去空白、禁 NUL、上限 128 字符，与 `agent_instance_presence.device_label` 一致）。认证成功立即写入初始在线记录，心跳更新 `last_seen_at` 并通过 `COALESCE` 仅在传入非空值时更新 `device_label`（旧客户端省略字段不清空已有设备名；乱序较早时间戳不回退时间或设备名）。

前端执行端列表保持单一 `role="list"` 结构，当两个及以上实例共享非空 `hostDeviceKey` 时在同一列表内渲染设备分组头（优先选用已上报心跳且非 6 位短 ID 回退值的 `deviceLabel`，其次选用任意非短 ID 的 `deviceLabel`）并展示角色描述与能力数量；详情页展示角色描述、`Member dispatch` 约束与只读 `Capabilities` 卡片；看板派工弹框的 `Instance` 选择器补充展示描述、能力摘要与可见的 `#label`（沿用既有权限边界，非 owner/admin 选择他人实例时不暴露 `#label`）。

相关决策参见 [agent-instance-dispatch](./2026-12-14-agent-instance-dispatch.md) 与 [board-agent-definition](../feature/2026-12-21-board-agent-definition.md)。

## Alternatives considered

- **单 `AgentInstance` + 嵌套子表 `agent_instance_profile`**：可在同一设备上只维护一条连接和一份凭据，但需要把 `(instanceId, profileId)` 贯穿派工资格、租约、WebSocket v1 协议、运行历史与看板 UI，改动面大且与现有按实例授权/暂停/试运行的模型割裂。相比之下直接复用独立 `AgentInstance` 可零返工复用 WP2/WP5 全部机制。
- **把本机 Agent 的 MCP/Skill 配置完全放到 CodeSpace `AgentDefinition` 维护**：便于团队内复用模板，但本机 MCP 进程路径、凭据与已装 Skill 只在用户宿主可见，服务端无法托管个人设备的私有运行环境，也容易污染团队共享 Agent 列表。插件端主配、CodeSpace 保存非敏感摘要更符合当前执行端边界。

## Consequences

- **收益**：看板 `Instance` 精准派工、`Member` 标签路由、仓库授权、暂停/撤销、试运行与历史快照全部直接复用现有表和协议；专职角色可开启 `requireLabelMatch` 防止误抢无标签卡片；同一设备下的多角色在 UI 中可通过 `hostDeviceKey` 聚合并呈现差异化描述与能力。
- **代价与边界**：同一设备多角色对应多条 `AgentInstance` 行与独立连接，列表与看板选择器需要靠 `displayName`、`hostDeviceKey` 和摘要区分；本笔记仅覆盖阶段 1（CodeSpace 端元信息与路由约束），阶段 2/3（`metis-codespace` 插件端多 Profile 管理、并发 Runner 与 MetisWork `agentPreset` 接入）独立推进；历史 `0254_agent_instance.sql` 保持不变，由新脚本 `0268` 完成增量升级。

## Testing

- 后端定向单测：`cd backend && dotnet test tests/CodeSpace.UnitTests --filter "FullyQualifiedName~AgentInstance|FullyQualifiedName~BoardDispatch" --logger "console;verbosity=minimal"` 通过 47 项（失败 0，耗时 622 ms），覆盖 `AgentInstanceDto` 序列化边界、`AgentInstanceProfileMetadata` 输入上限/去重/无序集合判等、`ResolveDisplayName` 空白回退，以及 `BoardDispatchEligibility` 在 `Member` / `Instance` 模式、空白/畸形标签 JSON 与标签不匹配下的判定。
- 后端定向集成测试（真实 PostgreSQL）：`cd backend && CODESPACE_VARIABLE_MASTER_KEY="$(openssl rand -base64 32)" dotnet test tests/CodeSpace.IntegrationTests --filter "FullyQualifiedName~AgentInstanceManagementTests|FullyQualifiedName~AgentInstanceBoardDispatchFlowTests" --logger "console;verbosity=minimal" --blame-hang-timeout 3m` 通过 67 项（失败 0，耗时 12 s），覆盖 `requireLabelMatch` 在待办列表、`CheckClaimAsync`、`ListPendingNotificationsAsync` 三条路径的一致性，重复绑定 `Existing` 不覆写元数据、`settings` 传 `null` 保持不变、非 owner（Admin）返回 `Forbidden` 拒绝，以及 `cloud` 空白 `DisplayName` 在 `AgentInstanceProjection` 与 `AgentRunService` 快照中统一回退为 `"云端执行端"`。
- 前端定向测试与生产构建：`cd frontend && pnpm exec vitest run 'src/routes/_app.teams.$teamSlug.agents.instances.index.test.tsx' src/components/agents/instances/ && pnpm run build`，2 个测试文件共 29 项通过（失败 0），覆盖同设备混合已上线短 ID 与较旧真实设备名时分组头选取真实设备名、单实例带 `hostDeviceKey` 不渲染分组头，以及 `tsc -b && vite build` 通过（3.50 s）。
