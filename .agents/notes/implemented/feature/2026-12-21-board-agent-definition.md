# Agent Note: 看板内置派工按团队 Agent 执行

Status: implemented

## Problem

看板和工作流需要选择团队 Agent。定义可改名、编辑或删除，重试不能把同一次指派变成另一次执行，历史卡片也不能展示后来改过的名字。

## Decision

看板派工和工作流建卡、派工仅在显式 Builtin 时接受 agentDefinitionId，与非空 harness、model 互斥。卡片描述（空时用标题）是任务目标，仓库、提交和验收条件归卡片派工。AgentDefinitionResolver 只解析本团队未删除的工作定义，沿用其系统提示、模型、凭据引用、技能和工具。执行端沿用默认 Harness 和运行时模型适配规则。

BuiltInDispatchBridge 先按未展开的任务指纹回放，只有新运行才解析定义。同一请求换定义或在自定义与定义间切换均冲突。已关闭的派工不再提交，按原运行的定义和工作流标识核对。定义改名或删除不妨碍重试。新增的名称和工作流来源为空时不参与序列化，保留旧请求指纹。

工作流选择 Agent 时，工作流是授权来源，看板是执行生命周期的所有者。派工服务从服务端 BoardActor 取得来源运行标识，用同团队、同卡片、同请求的 Builtin 分派和 Dispatched 事件核对操作人。准入时按仍有效的工作流授权校验，保留原始授权凭据，但不设置 AgentRun.WorkflowRunId。请求 JSON 和调用者提供的任务凭据不能授予权限。普通看板仍校验当前用户。

领取、重新接管和工具调用复验时，服务端依据派工记录绑定的实际运行和事件认定来源，核对工作流原始凭据、团队、成员资格、权限及执行上限。仅这样验证的独立看板任务允许来源工作流及其祖先已成功结束；取消、失败和撤权仍阻止执行。普通工作流子任务保留父运行关联与终态取消规则。

AgentRun 的现有定义列供统计使用，名称与运行配置一起冻结在任务快照。卡片只从同团队、同指派版本的运行批量读取标识与名称，事件不复制配置。

## Alternatives considered

实时关联定义表可以省去名称快照，但改名会改变历史。把展开的配置纳入指纹便于比较完整任务，但配置编辑会让原请求无法重放。

把来源工作流直接作为父运行可复用子任务生命周期，但工作流派工后立即成功时，领取和启动检查都会取消已经交给看板的任务。不能为此取消普通子任务的终态检查。

## Consequences

无需迁移或回填；缺少名称快照的旧运行不按当前定义补名。显式重派用新请求号并重新解析。工作流派工无需等待节点就能继续执行；授权复验和关闭后重试需要保留派工来源记录，列表仍使用单次批量投影。

## Testing

在 backend 下执行 dotnet test tests/CodeSpace.UnitTests --filter FullyQualifiedName~BoardWp5DispatchIntegrationUnitTests 和 dotnet test tests/CodeSpace.IntegrationTests --filter 'FullyQualifiedName~BoardWp5DispatchIntegrationFlowTests|FullyQualifiedName~AgentDispatchMigrationCompatibilityTests|FullyQualifiedName~AgentRunExecutorTests.Cancels_a_branch_run'。隔离 PostgreSQL 17 验证配置继承、统计、跨团队拒绝、事务回滚、权限、重试、重派、事件边界和迁移兼容；单测覆盖旧指纹输入及缺失或异常的历史名称。真实引擎执行建卡派工后直接结束，再由 AgentRunExecutor 驱动本地脚本，验证成功交付与撤权拒绝。
