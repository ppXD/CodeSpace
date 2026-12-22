# Agent Note: 看板内置派工按团队 Agent 执行

Status: implemented

## Problem

看板和工作流需要选择团队 Agent。定义可改名、编辑或删除，重试不能把同一次指派变成另一次执行，历史卡片也不能展示后来改过的名字。

派工与执行是异步的。领取后、启动前来源可能失败或取消；原地 Continue 又会复用运行标识和授权凭据，当前状态不能证明排队任务属于本次执行。

## Decision

看板派工和工作流建卡、派工仅在显式 Builtin 时接受 agentDefinitionId，与非空 harness、model 互斥。卡片描述（空时用标题）是任务目标，仓库、提交和验收条件归卡片派工。AgentDefinitionResolver 只解析本团队未删除的工作定义，沿用其系统提示、模型、凭据引用、技能和工具。执行端沿用默认 Harness 和运行时模型适配规则。

BuiltInDispatchBridge 先按未展开的任务指纹回放，只有新运行才解析定义。同一请求换定义或在自定义与定义间切换均冲突。已关闭的派工不再提交，按原运行的定义和工作流标识核对。定义改名或删除不妨碍重试。新增的名称和工作流来源为空时不参与序列化，保留旧请求指纹。

工作流发起 Builtin 看板派工（含保存型团队 Agent 和内联配置）时，工作流是授权来源，看板是执行生命周期的所有者。派工服务从服务端 BoardActor 取得来源运行标识，用同团队、同卡片、同请求的 Builtin 分派和 Dispatched 事件核对操作人。准入时按仍有效的工作流授权校验，保留原始授权凭据，但不设置 AgentRun.WorkflowRunId。请求 JSON 和调用者提供的任务凭据不能授予权限。普通看板仍校验当前用户。

仅独立工作流看板派工在准入时把已核验的来源行 Generation 冻结到任务快照 boardWorkflowGeneration，不采信传入任务中的值。引擎节点在派工事务中通过 RunGenerationFence 按当前执行持有的代次加共享锁，防止旧节点读到新代次后以新身份派工。快照在指纹计算和重放判断之后生成，重试不刷新代次。

子工作流成功后，祖先可以失败或取消再原地 Continue，而子工作流本身的代次不变。因此 `ChildWorkflow` 授权凭据在签发时冻结父运行代次 `parentGeneration`；嵌套派工准入和复验均核对每跳 `parentGeneration` 与祖先当前代次一致（缺失则拒绝），准入在事务内通过 `RunGenerationFence.TryLockAsync` 对祖先按冻结代次加共享锁，阻止孤儿子运行在祖先 Continue 后绑定到新代次。同时按从近到远的顺序把每级祖先的团队、运行标识和代次冻结到 boardWorkflowAncestors。只沿 ChildWorkflow 的授权关系回溯，遇到首个非子工作流即止；Replay、Rerun 指向历史运行的关系不传递授权。没有祖先时不写该字段，准入不沿用传入快照。

领取、每轮沙箱启动前、重新接管和工具调用都复用 EnsureAgentActionAsync。服务端依据派工记录绑定的实际运行和事件认定来源，核对来源代次、工作流原始凭据、团队、成员资格、权限及执行上限。准入与复验都按同团队运行和已签发凭据逐跳核对父指针、运行标识和来源类型，拒绝断链、循环、越深和缺失凭据。复验还要求整条链与快照长度、顺序及每项内容一致。仅这样验证的独立看板任务允许同代来源工作流及其祖先已成功结束；取消、失败和撤权仍阻止执行。普通工作流子任务保留父运行关联与终态取消规则。

AgentRun 的现有定义列供统计使用，名称与运行配置一起冻结在任务快照。卡片只从同团队、同指派版本的运行批量读取标识与名称，事件不复制配置。

## Alternatives considered

实时关联定义表可以省去名称快照，但改名会改变历史。把展开的配置纳入指纹便于比较完整任务，但配置编辑会让原请求无法重放。

把来源工作流直接作为父运行可复用子任务生命周期，但工作流派工后立即成功时，领取和启动检查都会取消已经交给看板的任务。不能为此取消普通子任务的终态检查。

## Consequences

无需迁移或回填；缺少名称快照的旧运行不按当前定义补名。显式重派用新请求号并重新解析。工作流派工无需等待节点就能继续执行；授权复验和关闭后重试需要保留派工来源记录，列表仍使用单次批量投影。

已绑定工作流的独立团队 Agent 任务缺少代次或代次不符时拒绝执行，不把缺失当作第 0 代。失败或取消后原地 Continue、卡住的 supervisor 重新调度都会递增代次，旧任务不能沿用新代次的授权。旧的嵌套任务缺少祖先快照时须显式重派，不能用当前链回填。每轮启动多一次授权复验，嵌套任务每跳联查运行与凭据；数据库检查与进程启动不是原子操作。

## Testing

在 backend 下执行 dotnet test tests/CodeSpace.UnitTests --filter FullyQualifiedName~BoardWp5DispatchIntegrationUnitTests 和 dotnet test tests/CodeSpace.IntegrationTests --filter 'FullyQualifiedName~BoardWp5DispatchIntegrationFlowTests|FullyQualifiedName~AgentDispatchMigrationCompatibilityTests|FullyQualifiedName~AgentRunExecutorTests.Cancels_a_branch_run'。隔离 PostgreSQL 17 验证配置继承、统计、跨团队拒绝、事务回滚、权限、重试、重派、事件边界和迁移兼容；单测覆盖旧指纹输入及缺失或异常的历史名称。真实引擎执行建卡派工后直接结束，再由 AgentRunExecutor 驱动本地脚本，验证成功交付与撤权拒绝。

在构建沙箱命令时改变来源状态，验证领取后取消、失败和跨代成功不会启动沙箱，同代成功仍可执行。用 ContinueRunAsync 验证失败和取消两条原地恢复路径，覆盖旧任务拒领、旧节点派工回滚、新代次正常领取、快照缺失和调用方回传旧快照。

Board_ancestry_admission 单测覆盖祖先快照顺序、凭据与父指针不一致、历史分叉边界和传入快照隔离。Nested_board_dispatch 集成用例通过 ISubworkflowService 建立三层运行，由叶子工作流执行建卡派工，覆盖父级、根级 Continue，同代成功、领取后跨代和快照损坏。
