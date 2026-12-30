using System.Text.Json;
using CodeSpace.Core.Services.Completion;
using CodeSpace.Core.Services.Workflows.Engine;
using CodeSpace.Core.Services.Workflows.ExternalTriggers;
using CodeSpace.Core.Services.Workflows.Nodes;
using CodeSpace.Core.Services.Workflows.Nodes.Builtin;
using CodeSpace.Core.Services.Workflows.Templates;
using Shouldly;

namespace CodeSpace.UnitTests.Workflows;

[Trait("Category", "Unit")]
public sealed class WorkflowTemplateCatalogTests
{
    private static (IWorkflowTemplateCatalog Catalog, INodeRegistry Registry, DefinitionValidator Validator, WorkflowTemplateInstantiator Instantiator) CreateSut()
    {
        INodeRuntime[] nodes =
        [
            new TriggerPrOpenedNode(),
            new TriggerManualNode(),
            new TriggerExternalNode(),
            new GitFetchPrDiffNode(null!),
            new LlmCompleteNode(null!, null!),
            new ChatPostMessageNode(null!, null!, null!),
            new GitPrReviewNode(null!),
            new BoardCreateCardNode(null!),
            new BoardWaitCardNode(null!),
            new BoardUpdateCardNode(null!),
            new LogicIfNode(),
            new GitOpenPullRequestNode(null!),
            new TerminalNode(),
        ];

        var registry = new NodeRegistry(nodes);
        var validator = new DefinitionValidator(registry, new ModeProfileRegistry());
        var catalog = new WorkflowTemplateCatalog();
        var instantiator = new WorkflowTemplateInstantiator(catalog, registry, validator);
        return (catalog, registry, validator, instantiator);
    }

    [Fact]
    public void All_catalog_templates_pass_definition_validator()
    {
        var (catalog, _, validator, instantiator) = CreateSut();
        var templates = catalog.ListTemplates();

        templates.Select(t => t.Id).ShouldContain(WorkflowTemplateCatalog.AiPrReviewId);
        templates.Select(t => t.Id).ShouldContain(WorkflowTemplateCatalog.RequirementToPrSingleId);

        var aiReview = instantiator.Build(new WorkflowTemplateRequest
        {
            TemplateId = WorkflowTemplateCatalog.AiPrReviewId,
        });
        validator.Validate(aiReview.Definition).IsValid.ShouldBeTrue();
        aiReview.Enabled.ShouldBeFalse();
        aiReview.Activations.Select(a => a.TypeKey).ShouldBe(["trigger.pr.opened"]);

        var boardId = Guid.NewGuid();
        var manual = instantiator.Build(new WorkflowTemplateRequest
        {
            TemplateId = WorkflowTemplateCatalog.RequirementToPrSingleId,
            SourceMode = "manual",
            BoardId = boardId,
        });
        validator.Validate(manual.Definition).IsValid.ShouldBeTrue();
        manual.Activations.ShouldBeEmpty();
        manual.ExternalTriggerSamplePayload.ShouldBeNull();
        manual.Definition.Nodes.Single(n => n.Id == "trigger").TypeKey.ShouldBe("trigger.manual");

        var external = instantiator.Build(new WorkflowTemplateRequest
        {
            TemplateId = WorkflowTemplateCatalog.RequirementToPrSingleId,
            SourceMode = "external",
            BoardId = boardId,
            EnableOnCreate = true,
        });
        validator.Validate(external.Definition).IsValid.ShouldBeTrue();
        external.Enabled.ShouldBeTrue();
        external.ExternalTriggerSamplePayload.HasValue.ShouldBeTrue();
        external.Definition.Nodes.Single(n => n.Id == "trigger").TypeKey.ShouldBe(ExternalTriggerSlug.TypeKey);
        var triggerSchema = external.Definition.Nodes.Single(n => n.Id == "trigger").Config.GetProperty("inputSchema");
        ExternalTriggerPayloadValidator.ValidateSchema(triggerSchema).ShouldBeEmpty();
        ExternalTriggerPayloadValidator.Validate(external.ExternalTriggerSamplePayload!.Value, triggerSchema).ShouldBeEmpty();
    }

    [Fact]
    public void Requirement_to_pr_external_mode_derives_enabled_external_trigger_activation()
    {
        var (_, _, _, instantiator) = CreateSut();

        var instance = instantiator.Build(new WorkflowTemplateRequest
        {
            TemplateId = WorkflowTemplateCatalog.RequirementToPrSingleId,
            SourceMode = "external",
            BoardId = Guid.NewGuid(),
        });

        instance.Activations.Count.ShouldBe(1);
        instance.Activations[0].TypeKey.ShouldBe(ExternalTriggerSlug.TypeKey);
        instance.Activations[0].Enabled.ShouldBeTrue();
        instance.Activations[0].Config.ValueKind.ShouldBe(JsonValueKind.Object);
    }

    [Fact]
    public void Requirement_to_pr_dag_uses_only_supported_condition_evaluator_operators()
    {
        var (_, _, _, instantiator) = CreateSut();

        var instance = instantiator.Build(new WorkflowTemplateRequest
        {
            TemplateId = WorkflowTemplateCatalog.RequirementToPrSingleId,
            SourceMode = "manual",
            BoardId = Guid.NewGuid(),
        });

        var ifNodes = instance.Definition.Nodes.Where(n => n.TypeKey == "logic.if").ToList();
        ifNodes.Count.ShouldBe(5);

        var checkMissingPr = ifNodes.Single(n => n.Id == "check_missing_pr");
        var checkNotTimedOut = ifNodes.Single(n => n.Id == "check_not_timed_out");
        var checkHasRepo = ifNodes.Single(n => n.Id == "check_has_repo");
        var checkHasBranch = ifNodes.Single(n => n.Id == "check_has_branch");
        var checkHasChanges = ifNodes.Single(n => n.Id == "check_has_changes");

        var missingPrCondition = checkMissingPr.Config.GetProperty("condition").GetString();
        var notTimedOutCondition = checkNotTimedOut.Config.GetProperty("condition").GetString();
        var hasRepoCondition = checkHasRepo.Config.GetProperty("condition").GetString();
        var hasBranchCondition = checkHasBranch.Config.GetProperty("condition").GetString();
        var hasChangesCondition = checkHasChanges.Config.GetProperty("condition").GetString();

        missingPrCondition.ShouldBe("{{nodes.wait_card.outputs.prUrl}} is_empty");
        notTimedOutCondition.ShouldBe("{{nodes.wait_card.outputs.timedOut}} == false");
        hasRepoCondition.ShouldBe("{{nodes.wait_card.outputs.repositoryId}} is_not_empty");
        hasBranchCondition.ShouldBe("{{nodes.wait_card.outputs.branchName}} is_not_empty");
        hasChangesCondition.ShouldBe("{{nodes.wait_card.outputs.changedFilesCount}} > 0");

        foreach (var condition in new[] { missingPrCondition!, notTimedOutCondition!, hasRepoCondition!, hasBranchCondition!, hasChangesCondition! })
        {
            condition.ShouldNotContain("&&");
            condition.ShouldNotContain("||");
        }

        // Verify fallback guard chain before open_pr.
        instance.Definition.Edges.ShouldContain(e => e.From == "check_missing_pr" && e.SourceHandle == "false" && e.To == "end_delivered");
        instance.Definition.Edges.ShouldContain(e => e.From == "check_missing_pr" && e.SourceHandle == "true" && e.To == "check_not_timed_out");
        instance.Definition.Edges.ShouldContain(e => e.From == "check_not_timed_out" && e.SourceHandle == "false" && e.To == "end_timed_out");
        instance.Definition.Edges.ShouldContain(e => e.From == "check_not_timed_out" && e.SourceHandle == "true" && e.To == "check_has_repo");
        instance.Definition.Edges.ShouldContain(e => e.From == "check_has_repo" && e.SourceHandle == "false" && e.To == "end_no_repo");
        instance.Definition.Edges.ShouldContain(e => e.From == "check_has_repo" && e.SourceHandle == "true" && e.To == "check_has_branch");
        instance.Definition.Edges.ShouldContain(e => e.From == "check_has_branch" && e.SourceHandle == "false" && e.To == "end_no_pr");
        instance.Definition.Edges.ShouldContain(e => e.From == "check_has_branch" && e.SourceHandle == "true" && e.To == "check_has_changes");
        instance.Definition.Edges.ShouldContain(e => e.From == "check_has_changes" && e.SourceHandle == "false" && e.To == "end_no_changes");
        instance.Definition.Edges.ShouldContain(e => e.From == "check_has_changes" && e.SourceHandle == "true" && e.To == "open_pr");
        instance.Definition.Edges.ShouldContain(e => e.From == "open_pr" && e.To == "sync_pr_url");
        instance.Definition.Edges.ShouldContain(e => e.From == "sync_pr_url" && e.To == "end_pr_opened");

        // Verify terminal nodes emit the unified workflow output contract.
        foreach (var terminalId in new[] { "end_delivered", "end_timed_out", "end_no_repo", "end_no_pr", "end_no_changes", "end_pr_opened" })
        {
            var terminal = instance.Definition.Nodes.Single(n => n.Id == terminalId);
            terminal.TypeKey.ShouldBe("builtin.terminal");
            foreach (var key in new[] { "cardId", "status", "prUrl", "branchName", "deliverySummary", "timedOut" })
                terminal.Inputs.TryGetProperty(key, out _).ShouldBeTrue($"Terminal '{terminalId}' should expose output '{key}'.");
        }
    }

    [Fact]
    public void Requirement_to_pr_fallback_binds_default_branch_from_wait_card()
    {
        var (_, _, _, instantiator) = CreateSut();
        var projectId = Guid.NewGuid();
        var repositoryId = Guid.NewGuid();
        var agentInstanceId = Guid.NewGuid();

        var instance = instantiator.Build(new WorkflowTemplateRequest
        {
            TemplateId = WorkflowTemplateCatalog.RequirementToPrSingleId,
            SourceMode = "manual",
            BoardId = Guid.NewGuid(),
            ProjectId = projectId,
            RepositoryId = repositoryId,
            DispatchMode = "Instance",
            TargetAgentInstanceId = agentInstanceId,
        });

        var createCard = instance.Definition.Nodes.Single(n => n.Id == "create_card");
        createCard.Inputs.GetProperty("splitMode").GetString().ShouldBe("single");
        createCard.Inputs.GetProperty("projectId").GetString().ShouldBe(projectId.ToString());
        createCard.Inputs.GetProperty("repositoryId").GetString().ShouldBe(repositoryId.ToString());
        createCard.Inputs.GetProperty("dispatchMode").GetString().ShouldBe("Instance");
        createCard.Inputs.GetProperty("targetAgentInstanceId").GetString().ShouldBe(agentInstanceId.ToString());

        var openPr = instance.Definition.Nodes.Single(n => n.Id == "open_pr");
        openPr.TypeKey.ShouldBe("git.open_pr");
        openPr.Inputs.GetProperty("repositoryId").GetString().ShouldBe("{{nodes.wait_card.outputs.repositoryId}}");
        openPr.Inputs.GetProperty("sourceBranch").GetString().ShouldBe("{{nodes.wait_card.outputs.branchName}}");
        openPr.Inputs.GetProperty("targetBranch").GetString().ShouldBe("{{nodes.wait_card.outputs.defaultBranch}}");
        openPr.Inputs.GetProperty("title").GetString().ShouldBe("{{trigger.title}}");

        var syncPr = instance.Definition.Nodes.Single(n => n.Id == "sync_pr_url");
        syncPr.TypeKey.ShouldBe("board.update_card");
        syncPr.Inputs.GetProperty("cardId").GetString().ShouldBe("{{nodes.create_card.outputs.cardId}}");
        syncPr.Inputs.GetProperty("prUrl").GetString().ShouldBe("{{nodes.open_pr.outputs.url}}");
    }

    [Fact]
    public void Requirement_to_pr_rejects_missing_board_id_or_invalid_source_mode()
    {
        var (_, _, _, instantiator) = CreateSut();

        Should.Throw<WorkflowTemplateValidationException>(() => instantiator.Build(new WorkflowTemplateRequest
        {
            TemplateId = WorkflowTemplateCatalog.RequirementToPrSingleId,
            SourceMode = "manual",
            BoardId = null,
        }));

        Should.Throw<WorkflowTemplateValidationException>(() => instantiator.Build(new WorkflowTemplateRequest
        {
            TemplateId = WorkflowTemplateCatalog.RequirementToPrSingleId,
            SourceMode = "schedule",
            BoardId = Guid.NewGuid(),
        }));

        Should.Throw<WorkflowTemplateValidationException>(() => instantiator.Build(new WorkflowTemplateRequest
        {
            TemplateId = WorkflowTemplateCatalog.RequirementToPrSingleId,
            SourceMode = "manual",
            BoardId = Guid.NewGuid(),
            DispatchMode = "UnknownMode",
        }));

        Should.Throw<WorkflowTemplateValidationException>(() => instantiator.Build(new WorkflowTemplateRequest
        {
            TemplateId = WorkflowTemplateCatalog.RequirementToPrSingleId,
            SourceMode = "manual",
            BoardId = Guid.NewGuid(),
            DispatchMode = "Instance",
            TargetAgentInstanceId = null,
        }));

        Should.Throw<WorkflowTemplateValidationException>(() => instantiator.Build(new WorkflowTemplateRequest
        {
            TemplateId = WorkflowTemplateCatalog.RequirementToPrSingleId,
            SourceMode = "manual",
            BoardId = Guid.NewGuid(),
            AgentDefinitionId = Guid.NewGuid(),
        }));

        Should.Throw<WorkflowTemplateValidationException>(() => instantiator.Build(new WorkflowTemplateRequest
        {
            TemplateId = WorkflowTemplateCatalog.RequirementToPrSingleId,
            SourceMode = "manual",
            BoardId = Guid.NewGuid(),
            DispatchMode = "Member",
            AssigneeUserId = Guid.NewGuid(),
            AgentDefinitionId = Guid.NewGuid(),
        }));

        Should.Throw<KeyNotFoundException>(() => instantiator.Build(new WorkflowTemplateRequest
        {
            TemplateId = "does-not-exist",
        }));
    }

    [Fact]
    public void Requirement_to_pr_source_fields_avoid_fail_on_bound_empty_traps()
    {
        var (_, _, _, instantiator) = CreateSut();
        var boardId = Guid.NewGuid();

        var manual = instantiator.Build(new WorkflowTemplateRequest
        {
            TemplateId = WorkflowTemplateCatalog.RequirementToPrSingleId,
            SourceMode = "manual",
            BoardId = boardId,
        });
        var manualCreateInputs = manual.Definition.Nodes.Single(n => n.Id == "create_card").Inputs;
        manualCreateInputs.GetProperty("sourceType").GetString().ShouldBe("manual");
        manualCreateInputs.TryGetProperty("sourceId", out _).ShouldBeFalse();
        manualCreateInputs.TryGetProperty("sourceUrl", out _).ShouldBeFalse();
        manualCreateInputs.TryGetProperty("acceptanceCriteria", out _).ShouldBeFalse();

        var external = instantiator.Build(new WorkflowTemplateRequest
        {
            TemplateId = WorkflowTemplateCatalog.RequirementToPrSingleId,
            SourceMode = "external",
            BoardId = boardId,
        });
        var externalSchema = external.Definition.Nodes.Single(n => n.Id == "trigger").Config.GetProperty("inputSchema");
        externalSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToList()
            .ShouldBe(["title", "description", "sourceId"]);
        var externalCreateInputs = external.Definition.Nodes.Single(n => n.Id == "create_card").Inputs;
        externalCreateInputs.GetProperty("sourceType").GetString().ShouldBe("external");
        externalCreateInputs.GetProperty("sourceId").GetString().ShouldBe("{{trigger.sourceId}}");
        externalCreateInputs.TryGetProperty("sourceUrl", out _).ShouldBeFalse();
        externalCreateInputs.TryGetProperty("acceptanceCriteria", out _).ShouldBeFalse();

        var externalWithUrl = instantiator.Build(new WorkflowTemplateRequest
        {
            TemplateId = WorkflowTemplateCatalog.RequirementToPrSingleId,
            SourceMode = "external",
            BoardId = boardId,
            BindSourceUrl = true,
            DispatchMode = "Builtin",
            AgentDefinitionId = Guid.NewGuid(),
        });
        var externalWithUrlSchema = externalWithUrl.Definition.Nodes.Single(n => n.Id == "trigger").Config.GetProperty("inputSchema");
        externalWithUrlSchema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToList()
            .ShouldBe(["title", "description", "sourceId", "sourceUrl"]);
        externalWithUrl.ExternalTriggerSamplePayload.ShouldNotBeNull();
        externalWithUrl.ExternalTriggerSamplePayload.Value.TryGetProperty("sourceUrl", out var sampleUrl).ShouldBeTrue();
        sampleUrl.GetString().ShouldNotBeNullOrWhiteSpace();
        ExternalTriggerPayloadValidator.Validate(externalWithUrl.ExternalTriggerSamplePayload.Value, externalWithUrlSchema).ShouldBeEmpty();
        var externalWithUrlInputs = externalWithUrl.Definition.Nodes.Single(n => n.Id == "create_card").Inputs;
        externalWithUrlInputs.GetProperty("sourceUrl").GetString().ShouldBe("{{trigger.sourceUrl}}");
        externalWithUrlInputs.GetProperty("acceptanceCriteria").GetString().ShouldBe("{{trigger.acceptanceCriteria}}");
    }
}
