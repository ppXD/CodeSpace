using System.Text.Json;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Services.Workflows.ExternalTriggers;
using CodeSpace.Messages.Dtos.Workflows;
using CodeSpace.Messages.Queries.Workflows;

namespace CodeSpace.Core.Services.Workflows.Templates;

public sealed class WorkflowTemplateCatalog : IWorkflowTemplateCatalog, ISingletonDependency
{
    public const string AiPrReviewId = "ai-pr-review";
    public const string RequirementToPrSingleId = "requirement-to-pr-single";

    public const string SourceModeManual = "manual";
    public const string SourceModeExternal = "external";

    private static readonly string[] RequirementSourceModes = [SourceModeManual, SourceModeExternal];
    private static readonly string[] OutputKeys = ["cardId", "status", "prUrl", "branchName", "deliverySummary", "timedOut"];

    private static readonly JsonElement EmptyObject = JsonSerializer.SerializeToElement(new { });

    private static readonly JsonElement RequirementExternalEnvelopeSchema = ParseJson("""
        {
          "type": "object",
          "properties": {
            "title": { "type": "string", "title": "Title", "description": "Requirement title." },
            "description": { "type": "string", "title": "Description", "description": "Requirement details in markdown." },
            "sourceId": { "type": "string", "title": "Source ID", "description": "Stable external ID used with sourceType='external' for card deduplication." },
            "sourceUrl": { "type": "string", "title": "Source URL", "description": "Optional link back to the external requirement." },
            "acceptanceCriteria": { "type": "string", "title": "Acceptance criteria", "description": "Optional acceptance criteria forwarded to the executor." }
          },
          "required": ["title", "description", "sourceId"],
          "additionalProperties": false
        }
        """);

    private static readonly JsonElement RequirementExternalEnvelopeWithSourceUrlSchema = ParseJson("""
        {
          "type": "object",
          "properties": {
            "title": { "type": "string", "title": "Title", "description": "Requirement title." },
            "description": { "type": "string", "title": "Description", "description": "Requirement details in markdown." },
            "sourceId": { "type": "string", "title": "Source ID", "description": "Stable external ID used with sourceType='external' for card deduplication." },
            "sourceUrl": { "type": "string", "title": "Source URL", "description": "Link back to the external requirement (required when bindSourceUrl is enabled)." },
            "acceptanceCriteria": { "type": "string", "title": "Acceptance criteria", "description": "Optional acceptance criteria forwarded to the executor." }
          },
          "required": ["title", "description", "sourceId", "sourceUrl"],
          "additionalProperties": false
        }
        """);

    private static readonly JsonElement RequirementManualEnvelopeSchema = ParseJson("""
        {
          "type": "object",
          "properties": {
            "title": { "type": "string", "title": "Title", "description": "Requirement title." },
            "description": { "type": "string", "title": "Description", "description": "Requirement details in markdown." },
            "sourceUrl": { "type": "string", "title": "Source URL", "description": "Optional link back to the requirement (used when bindSourceUrl is enabled)." },
            "acceptanceCriteria": { "type": "string", "title": "Acceptance criteria", "description": "Optional acceptance criteria forwarded to the executor." }
          },
          "required": ["title", "description"],
          "additionalProperties": false
        }
        """);

    private static readonly JsonElement RequirementManualEnvelopeWithSourceUrlSchema = ParseJson("""
        {
          "type": "object",
          "properties": {
            "title": { "type": "string", "title": "Title", "description": "Requirement title." },
            "description": { "type": "string", "title": "Description", "description": "Requirement details in markdown." },
            "sourceUrl": { "type": "string", "title": "Source URL", "description": "Link back to the requirement (required when bindSourceUrl is enabled)." },
            "acceptanceCriteria": { "type": "string", "title": "Acceptance criteria", "description": "Optional acceptance criteria forwarded to the executor." }
          },
          "required": ["title", "description", "sourceUrl"],
          "additionalProperties": false
        }
        """);

    private static readonly JsonElement RequirementSamplePayload = ParseJson("""
        {
          "title": "为登录页增加短信验证码倒计时",
          "description": "用户点击获取验证码后按钮禁用 60 秒并显示剩余秒数，避免重复发送。",
          "sourceId": "req-2026-0001"
        }
        """);

    private static readonly JsonElement RequirementSamplePayloadWithSourceUrl = ParseJson("""
        {
          "title": "为登录页增加短信验证码倒计时",
          "description": "用户点击获取验证码后按钮禁用 60 秒并显示剩余秒数，避免重复发送。",
          "sourceId": "req-2026-0001",
          "sourceUrl": "https://example.com/requirements/req-2026-0001"
        }
        """);

    private static readonly JsonElement RequirementConfigSchema = ParseJson("""
        {
          "type": "object",
          "properties": {
            "name": { "type": "string", "title": "Name", "description": "Optional custom workflow name." },
            "sourceMode": { "type": "string", "enum": ["manual", "external"], "default": "manual", "title": "Source mode" },
            "boardId": { "type": "string", "format": "uuid", "title": "Board" },
            "projectId": { "type": "string", "format": "uuid", "title": "Project" },
            "repositoryId": { "type": "string", "format": "uuid", "title": "Repository" },
            "dispatchMode": { "type": "string", "enum": ["Member", "Instance", "Builtin"], "title": "Dispatch mode" },
            "assigneeUserId": { "type": "string", "format": "uuid", "title": "Assignee member" },
            "targetAgentInstanceId": { "type": "string", "format": "uuid", "title": "Target agent instance" },
            "agentDefinitionId": { "type": "string", "format": "uuid", "title": "Built-in agent definition" },
            "bindSourceUrl": { "type": "boolean", "default": false, "title": "Bind source URL" },
            "enableOnCreate": { "type": "boolean", "default": false, "title": "Enable on create" }
          },
          "required": ["boardId"]
        }
        """);

    private readonly IReadOnlyList<WorkflowTemplateDescriptor> _descriptors;
    private readonly IReadOnlyDictionary<string, WorkflowTemplateDescriptor> _byId;

    public WorkflowTemplateCatalog()
    {
        _descriptors =
        [
            new WorkflowTemplateDescriptor
            {
                Id = AiPrReviewId,
                Name = "AI PR Review",
                Description = "On PR opened: AI reviews the diff, posts an approval card (2 approvals, any block, 24h deadline), then submits the verdict back to the PR. Pick a channel, then enable.",
                RequiresSetup = true,
                SourceModes = Array.Empty<string>(),
                DefaultEnabled = false,
                ConfigSchema = ParseJson("""{ "type": "object", "properties": {} }"""),
                Build = BuildAiPrReview,
            },
            new WorkflowTemplateDescriptor
            {
                Id = RequirementToPrSingleId,
                Name = "需求交付到 PR（单项目）",
                Description = "从手动输入或 External API 接收标准需求信封，创建看板卡片并等待交付；若交付未附带 PR 且已有产出分支，则自动兜底开 PR 并回写卡片。",
                RequiresSetup = true,
                SourceModes = RequirementSourceModes,
                DefaultEnabled = false,
                ConfigSchema = RequirementConfigSchema,
                Build = BuildRequirementToPrSingle,
            },
        ];

        _byId = _descriptors.ToDictionary(d => d.Id, StringComparer.Ordinal);
    }

    public IReadOnlyList<WorkflowTemplateDto> ListTemplates() =>
        _descriptors.Select(d => new WorkflowTemplateDto
        {
            Id = d.Id,
            Name = d.Name,
            Description = d.Description,
            RequiresSetup = d.RequiresSetup,
            SourceModes = d.SourceModes,
            DefaultEnabled = d.DefaultEnabled,
            ConfigSchema = d.ConfigSchema.Clone(),
        }).ToList();

    public WorkflowTemplateDescriptor? Get(string templateId)
    {
        if (string.IsNullOrWhiteSpace(templateId)) return null;
        return _byId.GetValueOrDefault(templateId.Trim());
    }

    private static WorkflowTemplateBuildOutput BuildAiPrReview(WorkflowTemplateRequest request)
    {
        var definition = new WorkflowDefinition
        {
            SchemaVersion = WorkflowDefinition.CurrentSchemaVersion,
            Nodes =
            [
                new NodeDefinition
                {
                    Id = "trigger",
                    TypeKey = "trigger.pr.opened",
                    Label = "When PR opened",
                    Config = EmptyObject.Clone(),
                    Inputs = EmptyObject.Clone(),
                    Position = new NodePosition { X = 80, Y = 40 },
                },
                new NodeDefinition
                {
                    Id = "fetch_diff",
                    TypeKey = "git.fetch_pr_diff",
                    Label = "Fetch PR diff",
                    Config = EmptyObject.Clone(),
                    Inputs = ToElement(new Dictionary<string, object?>
                    {
                        ["repositoryId"] = "{{trigger.repositoryId}}",
                        ["number"] = "{{trigger.number}}",
                    }),
                    Position = new NodePosition { X = 80, Y = 200 },
                },
                new NodeDefinition
                {
                    Id = "review_llm",
                    TypeKey = "llm.complete",
                    Label = "AI review",
                    Config = ToElement(new Dictionary<string, object?>
                    {
                        ["provider"] = "Anthropic",
                        ["model"] = "claude-sonnet-4-5",
                        ["maxTokens"] = 3000,
                        ["temperature"] = 0.2,
                    }),
                    Inputs = ToElement(new Dictionary<string, object?>
                    {
                        ["systemPrompt"] = "You are a senior engineer reviewing a pull request. In under 12 lines of GitHub-flavoured markdown, summarise the risk — correctness, security, edge cases — and whether it's safe to merge. End with a one-line recommendation.",
                        ["userPrompt"] = "PR title: {{trigger.title}}\n\nDescription:\n{{trigger.body}}\n\nDiff:\n{{nodes.fetch_diff.outputs.files}}",
                    }),
                    Position = new NodePosition { X = 80, Y = 360 },
                },
                new NodeDefinition
                {
                    Id = "review_gate",
                    TypeKey = "chat.post_message",
                    Label = "Approval gate",
                    Config = ToElement(new Dictionary<string, object?>
                    {
                        ["waitForResponse"] = true,
                        ["resolve"] = new Dictionary<string, object?>
                        {
                            ["mode"] = "quorum",
                            ["count"] = 2,
                            ["deadlineSeconds"] = 86400,
                            ["onTimeout"] = "request_changes",
                        },
                    }),
                    Inputs = ToElement(new Dictionary<string, object?>
                    {
                        ["body"] = "🔍 **PR #{{trigger.number}} — {{trigger.title}}**\nNeeds 2 approvals; any “Request changes” blocks. Auto-requests changes if undecided in 24h.\n\n{{nodes.review_llm.outputs.text}}",
                        ["actions"] = new[]
                        {
                            new Dictionary<string, object?> { ["key"] = "approve", ["label"] = "✅ Approve", ["style"] = "Primary" },
                            new Dictionary<string, object?> { ["key"] = "request_changes", ["label"] = "🛑 Request changes", ["style"] = "Danger", ["vetoes"] = true, ["requiresComment"] = true },
                        },
                    }),
                    Position = new NodePosition { X = 80, Y = 520 },
                },
                new NodeDefinition
                {
                    Id = "submit_review",
                    TypeKey = "git.pr_review",
                    Label = "Submit review",
                    Config = EmptyObject.Clone(),
                    Inputs = ToElement(new Dictionary<string, object?>
                    {
                        ["repositoryId"] = "{{trigger.repositoryId}}",
                        ["number"] = "{{trigger.number}}",
                        ["verdict"] = "{{nodes.review_gate.outputs.action}}",
                        ["body"] = "{{nodes.review_gate.outputs.comment}}",
                        ["actAsUserId"] = "{{nodes.review_gate.outputs.by}}",
                    }),
                    Position = new NodePosition { X = 80, Y = 700 },
                },
                new NodeDefinition
                {
                    Id = "end",
                    TypeKey = "builtin.terminal",
                    Label = "Done",
                    Config = EmptyObject.Clone(),
                    Inputs = EmptyObject.Clone(),
                    Position = new NodePosition { X = 80, Y = 860 },
                },
            ],
            Edges =
            [
                new EdgeDefinition { From = "trigger", To = "fetch_diff" },
                new EdgeDefinition { From = "fetch_diff", To = "review_llm" },
                new EdgeDefinition { From = "review_llm", To = "review_gate" },
                new EdgeDefinition { From = "review_gate", To = "submit_review" },
                new EdgeDefinition { From = "submit_review", To = "end" },
            ],
        };

        return new WorkflowTemplateBuildOutput { Definition = definition };
    }

    private static WorkflowTemplateBuildOutput BuildRequirementToPrSingle(WorkflowTemplateRequest request)
    {
        var sourceMode = NormalizeSourceMode(request.SourceMode);
        if (request.BoardId is null || request.BoardId == Guid.Empty)
            throw new WorkflowTemplateValidationException("Template 'requirement-to-pr-single' requires a non-empty boardId.");

        var dispatchMode = NormalizeAndValidateDispatchMode(request);

        var envelopeSchema = sourceMode == SourceModeExternal
            ? (request.BindSourceUrl ? RequirementExternalEnvelopeWithSourceUrlSchema : RequirementExternalEnvelopeSchema)
            : (request.BindSourceUrl ? RequirementManualEnvelopeWithSourceUrlSchema : RequirementManualEnvelopeSchema);

        var triggerNode = sourceMode == SourceModeExternal
            ? new NodeDefinition
            {
                Id = "trigger",
                TypeKey = ExternalTriggerSlug.TypeKey,
                Label = "External API",
                Config = ToElement(new Dictionary<string, object?>
                {
                    ["inputSchema"] = envelopeSchema,
                }),
                Inputs = EmptyObject.Clone(),
                Position = new NodePosition { X = 240, Y = 40 },
            }
            : new NodeDefinition
            {
                Id = "trigger",
                TypeKey = "trigger.manual",
                Label = "Manual start",
                Config = EmptyObject.Clone(),
                Inputs = EmptyObject.Clone(),
                Position = new NodePosition { X = 240, Y = 40 },
            };

        var createCardInputs = new Dictionary<string, object?>
        {
            ["boardId"] = request.BoardId.Value.ToString(),
            ["title"] = "{{trigger.title}}",
            ["description"] = "{{trigger.description}}",
            ["splitMode"] = "single",
            ["sourceType"] = sourceMode == SourceModeExternal ? SourceModeExternal : SourceModeManual,
        };

        if (sourceMode == SourceModeExternal)
            createCardInputs["sourceId"] = "{{trigger.sourceId}}";
        if (request.BindSourceUrl)
            createCardInputs["sourceUrl"] = "{{trigger.sourceUrl}}";

        if (request.ProjectId.HasValue && request.ProjectId.Value != Guid.Empty)
            createCardInputs["projectId"] = request.ProjectId.Value.ToString();
        if (request.RepositoryId.HasValue && request.RepositoryId.Value != Guid.Empty)
            createCardInputs["repositoryId"] = request.RepositoryId.Value.ToString();
        if (dispatchMode != null)
        {
            createCardInputs["dispatchMode"] = dispatchMode;
            createCardInputs["acceptanceCriteria"] = "{{trigger.acceptanceCriteria}}";
        }
        if (request.AssigneeUserId.HasValue && request.AssigneeUserId.Value != Guid.Empty)
            createCardInputs["assigneeUserId"] = request.AssigneeUserId.Value.ToString();
        if (request.TargetAgentInstanceId.HasValue && request.TargetAgentInstanceId.Value != Guid.Empty)
            createCardInputs["targetAgentInstanceId"] = request.TargetAgentInstanceId.Value.ToString();
        if (request.AgentDefinitionId.HasValue && request.AgentDefinitionId.Value != Guid.Empty)
            createCardInputs["agentDefinitionId"] = request.AgentDefinitionId.Value.ToString();

        var definition = new WorkflowDefinition
        {
            SchemaVersion = WorkflowDefinition.CurrentSchemaVersion,
            Inputs = BuildRequirementInputs(envelopeSchema),
            Outputs = BuildRequirementOutputs(),
            Nodes =
            [
                triggerNode,
                new NodeDefinition
                {
                    Id = "create_card",
                    TypeKey = "board.create_card",
                    Label = "Create card",
                    Config = EmptyObject.Clone(),
                    Inputs = ToElement(createCardInputs),
                    Position = new NodePosition { X = 240, Y = 190 },
                },
                new NodeDefinition
                {
                    Id = "wait_card",
                    TypeKey = "board.wait_card",
                    Label = "Wait for card",
                    Config = EmptyObject.Clone(),
                    Inputs = ToElement(new Dictionary<string, object?>
                    {
                        ["cardId"] = "{{nodes.create_card.outputs.cardId}}",
                        ["waitFor"] = "Delivered",
                    }),
                    Position = new NodePosition { X = 240, Y = 340 },
                },
                new NodeDefinition
                {
                    Id = "check_missing_pr",
                    TypeKey = "logic.if",
                    Label = "Missing PR URL?",
                    Config = ToElement(new Dictionary<string, object?>
                    {
                        ["condition"] = "{{nodes.wait_card.outputs.prUrl}} is_empty",
                    }),
                    Inputs = EmptyObject.Clone(),
                    Position = new NodePosition { X = 240, Y = 490 },
                },
                new NodeDefinition
                {
                    Id = "end_delivered",
                    TypeKey = "builtin.terminal",
                    Label = "Delivered",
                    Config = EmptyObject.Clone(),
                    Inputs = BuildTerminalOutputs("{{nodes.wait_card.outputs.prUrl}}"),
                    Position = new NodePosition { X = 40, Y = 660 },
                },
                new NodeDefinition
                {
                    Id = "check_not_timed_out",
                    TypeKey = "logic.if",
                    Label = "Did wait finish?",
                    Config = ToElement(new Dictionary<string, object?>
                    {
                        ["condition"] = "{{nodes.wait_card.outputs.timedOut}} == false",
                    }),
                    Inputs = EmptyObject.Clone(),
                    Position = new NodePosition { X = 400, Y = 580 },
                },
                new NodeDefinition
                {
                    Id = "end_timed_out",
                    TypeKey = "builtin.terminal",
                    Label = "Wait timed out",
                    Config = EmptyObject.Clone(),
                    Inputs = BuildTerminalOutputs("{{nodes.wait_card.outputs.prUrl}}"),
                    Position = new NodePosition { X = 220, Y = 720 },
                },
                new NodeDefinition
                {
                    Id = "check_has_repo",
                    TypeKey = "logic.if",
                    Label = "Has repository?",
                    Config = ToElement(new Dictionary<string, object?>
                    {
                        ["condition"] = "{{nodes.wait_card.outputs.repositoryId}} is_not_empty",
                    }),
                    Inputs = EmptyObject.Clone(),
                    Position = new NodePosition { X = 520, Y = 720 },
                },
                new NodeDefinition
                {
                    Id = "end_no_repo",
                    TypeKey = "builtin.terminal",
                    Label = "Completed without repo",
                    Config = EmptyObject.Clone(),
                    Inputs = BuildTerminalOutputs("{{nodes.wait_card.outputs.prUrl}}"),
                    Position = new NodePosition { X = 320, Y = 860 },
                },
                new NodeDefinition
                {
                    Id = "check_has_branch",
                    TypeKey = "logic.if",
                    Label = "Has produced branch?",
                    Config = ToElement(new Dictionary<string, object?>
                    {
                        ["condition"] = "{{nodes.wait_card.outputs.branchName}} is_not_empty",
                    }),
                    Inputs = EmptyObject.Clone(),
                    Position = new NodePosition { X = 640, Y = 860 },
                },
                new NodeDefinition
                {
                    Id = "end_no_pr",
                    TypeKey = "builtin.terminal",
                    Label = "Completed without PR",
                    Config = EmptyObject.Clone(),
                    Inputs = BuildTerminalOutputs("{{nodes.wait_card.outputs.prUrl}}"),
                    Position = new NodePosition { X = 420, Y = 1000 },
                },
                new NodeDefinition
                {
                    Id = "check_has_changes",
                    TypeKey = "logic.if",
                    Label = "Has changed files?",
                    Config = ToElement(new Dictionary<string, object?>
                    {
                        ["condition"] = "{{nodes.wait_card.outputs.changedFilesCount}} > 0",
                    }),
                    Inputs = EmptyObject.Clone(),
                    Position = new NodePosition { X = 760, Y = 1000 },
                },
                new NodeDefinition
                {
                    Id = "end_no_changes",
                    TypeKey = "builtin.terminal",
                    Label = "Completed without changes",
                    Config = EmptyObject.Clone(),
                    Inputs = BuildTerminalOutputs("{{nodes.wait_card.outputs.prUrl}}"),
                    Position = new NodePosition { X = 520, Y = 1140 },
                },
                new NodeDefinition
                {
                    Id = "open_pr",
                    TypeKey = "git.open_pr",
                    Label = "Open pull request",
                    Config = EmptyObject.Clone(),
                    Inputs = ToElement(new Dictionary<string, object?>
                    {
                        ["repositoryId"] = "{{nodes.wait_card.outputs.repositoryId}}",
                        ["sourceBranch"] = "{{nodes.wait_card.outputs.branchName}}",
                        ["targetBranch"] = "{{nodes.wait_card.outputs.defaultBranch}}",
                        ["title"] = "{{trigger.title}}",
                    }),
                    Position = new NodePosition { X = 880, Y = 1140 },
                },
                new NodeDefinition
                {
                    Id = "sync_pr_url",
                    TypeKey = "board.update_card",
                    Label = "Sync PR URL",
                    Config = EmptyObject.Clone(),
                    Inputs = ToElement(new Dictionary<string, object?>
                    {
                        ["cardId"] = "{{nodes.create_card.outputs.cardId}}",
                        ["prUrl"] = "{{nodes.open_pr.outputs.url}}",
                    }),
                    Position = new NodePosition { X = 880, Y = 1280 },
                },
                new NodeDefinition
                {
                    Id = "end_pr_opened",
                    TypeKey = "builtin.terminal",
                    Label = "PR opened",
                    Config = EmptyObject.Clone(),
                    Inputs = BuildTerminalOutputs("{{nodes.open_pr.outputs.url}}"),
                    Position = new NodePosition { X = 880, Y = 1420 },
                },
            ],
            Edges =
            [
                new EdgeDefinition { From = "trigger", To = "create_card" },
                new EdgeDefinition { From = "create_card", To = "wait_card" },
                new EdgeDefinition { From = "wait_card", To = "check_missing_pr" },
                new EdgeDefinition { From = "check_missing_pr", SourceHandle = "false", To = "end_delivered" },
                new EdgeDefinition { From = "check_missing_pr", SourceHandle = "true", To = "check_not_timed_out" },
                new EdgeDefinition { From = "check_not_timed_out", SourceHandle = "false", To = "end_timed_out" },
                new EdgeDefinition { From = "check_not_timed_out", SourceHandle = "true", To = "check_has_repo" },
                new EdgeDefinition { From = "check_has_repo", SourceHandle = "false", To = "end_no_repo" },
                new EdgeDefinition { From = "check_has_repo", SourceHandle = "true", To = "check_has_branch" },
                new EdgeDefinition { From = "check_has_branch", SourceHandle = "false", To = "end_no_pr" },
                new EdgeDefinition { From = "check_has_branch", SourceHandle = "true", To = "check_has_changes" },
                new EdgeDefinition { From = "check_has_changes", SourceHandle = "false", To = "end_no_changes" },
                new EdgeDefinition { From = "check_has_changes", SourceHandle = "true", To = "open_pr" },
                new EdgeDefinition { From = "open_pr", To = "sync_pr_url" },
                new EdgeDefinition { From = "sync_pr_url", To = "end_pr_opened" },
            ],
        };

        return new WorkflowTemplateBuildOutput
        {
            Definition = definition,
            ExternalTriggerSamplePayload = sourceMode == SourceModeExternal
                ? (request.BindSourceUrl ? RequirementSamplePayloadWithSourceUrl.Clone() : RequirementSamplePayload.Clone())
                : null,
        };
    }

    private static string NormalizeSourceMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return SourceModeManual;
        var mode = raw.Trim().ToLowerInvariant();
        return mode is SourceModeManual or SourceModeExternal
            ? mode
            : throw new WorkflowTemplateValidationException($"Invalid sourceMode '{raw}'. Expected 'manual' or 'external'.");
    }

    private static string? NormalizeAndValidateDispatchMode(WorkflowTemplateRequest request)
    {
        var hasAgentDefinitionId = request.AgentDefinitionId.HasValue && request.AgentDefinitionId.Value != Guid.Empty;

        if (string.IsNullOrWhiteSpace(request.DispatchMode))
        {
            if (hasAgentDefinitionId)
                throw new WorkflowTemplateValidationException("agentDefinitionId requires dispatchMode 'Builtin'.");
            return null;
        }

        var mode = request.DispatchMode.Trim();
        if (string.Equals(mode, "Member", StringComparison.OrdinalIgnoreCase))
        {
            if (hasAgentDefinitionId)
                throw new WorkflowTemplateValidationException("agentDefinitionId can only be used with dispatchMode 'Builtin'.");
            if (request.AssigneeUserId is null || request.AssigneeUserId == Guid.Empty)
                throw new WorkflowTemplateValidationException("dispatchMode 'Member' requires a non-empty assigneeUserId.");
            return "Member";
        }
        if (string.Equals(mode, "Instance", StringComparison.OrdinalIgnoreCase))
        {
            if (hasAgentDefinitionId)
                throw new WorkflowTemplateValidationException("agentDefinitionId can only be used with dispatchMode 'Builtin'.");
            if (request.TargetAgentInstanceId is null || request.TargetAgentInstanceId == Guid.Empty)
                throw new WorkflowTemplateValidationException("dispatchMode 'Instance' requires a non-empty targetAgentInstanceId.");
            return "Instance";
        }
        if (string.Equals(mode, "Builtin", StringComparison.OrdinalIgnoreCase))
        {
            if (!hasAgentDefinitionId)
                throw new WorkflowTemplateValidationException("dispatchMode 'Builtin' requires a non-empty agentDefinitionId.");
            return "Builtin";
        }

        throw new WorkflowTemplateValidationException($"Invalid dispatchMode '{request.DispatchMode}'. Expected 'Member', 'Instance', or 'Builtin'.");
    }

    private static JsonElement BuildTerminalOutputs(string prUrlExpression) =>
        ToElement(new Dictionary<string, object?>
        {
            ["cardId"] = "{{nodes.create_card.outputs.cardId}}",
            ["status"] = "{{nodes.wait_card.outputs.status}}",
            ["prUrl"] = prUrlExpression,
            ["branchName"] = "{{nodes.wait_card.outputs.branchName}}",
            ["deliverySummary"] = "{{nodes.wait_card.outputs.deliverySummary}}",
            ["timedOut"] = "{{nodes.wait_card.outputs.timedOut}}",
        });

    private static IReadOnlyList<WorkflowVariable> BuildRequirementInputs(JsonElement inputSchema) =>
        ExternalTriggerInputProjection.Apply(Array.Empty<WorkflowVariable>(), new WorkflowDefinition
        {
            Nodes =
            [
                new NodeDefinition
                {
                    Id = "trigger",
                    TypeKey = ExternalTriggerSlug.TypeKey,
                    Config = ToElement(new Dictionary<string, object?> { ["inputSchema"] = inputSchema }),
                },
            ],
            Edges = Array.Empty<EdgeDefinition>(),
        });

    private static IReadOnlyList<WorkflowVariable> BuildRequirementOutputs() =>
        OutputKeys.Select(key => new WorkflowVariable
        {
            Name = key,
            Schema = key == "timedOut"
                ? ParseJson("""{ "type": "boolean" }""")
                : ParseJson("""{ "type": ["string", "null"] }"""),
        }).ToArray();

    private static JsonElement ToElement<T>(T value) =>
        JsonSerializer.SerializeToElement(value, WorkflowJson.Options);

    private static JsonElement ParseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}
