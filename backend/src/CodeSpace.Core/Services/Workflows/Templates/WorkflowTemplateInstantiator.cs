using System.Text.Json;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Services.Workflows.Engine;
using CodeSpace.Core.Services.Workflows.ExternalTriggers;
using CodeSpace.Core.Services.Workflows.Nodes;
using CodeSpace.Messages.Commands.Workflows;
using CodeSpace.Messages.Dtos.Workflows;
using CodeSpace.Messages.Enums;

namespace CodeSpace.Core.Services.Workflows.Templates;

public sealed class WorkflowTemplateInstantiator : IScopedDependency
{
    private readonly IWorkflowTemplateCatalog _catalog;
    private readonly INodeRegistry _nodeRegistry;
    private readonly DefinitionValidator _validator;

    public WorkflowTemplateInstantiator(
        IWorkflowTemplateCatalog catalog,
        INodeRegistry nodeRegistry,
        DefinitionValidator validator)
    {
        _catalog = catalog;
        _nodeRegistry = nodeRegistry;
        _validator = validator;
    }

    public WorkflowTemplateInstance Build(WorkflowTemplateRequest request)
    {
        var descriptor = _catalog.Get(request.TemplateId)
            ?? throw new KeyNotFoundException($"Workflow template '{request.TemplateId}' was not found.");

        var built = descriptor.Build(request);

        var definition = ExternalTriggerDefinitionSync.Normalize(built.Definition);
        ExternalTriggerDefinitionSync.ValidateSchemas(definition);
        definition = definition with { Inputs = ExternalTriggerInputProjection.Apply(definition.Inputs, definition) };

        var validation = _validator.Validate(definition);
        if (!validation.IsValid)
            throw new WorkflowValidationException(validation.Errors);

        var activations = DeriveActivations(definition);
        var name = string.IsNullOrWhiteSpace(request.Name) ? descriptor.Name : request.Name.Trim();
        var enabled = request.EnableOnCreate ?? descriptor.DefaultEnabled;

        return new WorkflowTemplateInstance
        {
            Name = name,
            Description = descriptor.Description,
            Enabled = enabled,
            Definition = definition,
            Activations = activations,
            ExternalTriggerSamplePayload = built.ExternalTriggerSamplePayload,
        };
    }

    private IReadOnlyList<WorkflowActivationInput> DeriveActivations(WorkflowDefinition definition)
    {
        var emptyConfig = JsonSerializer.SerializeToElement(new { });
        var activations = new List<WorkflowActivationInput>();

        foreach (var node in definition.Nodes)
        {
            if (!_nodeRegistry.Contains(node.TypeKey)) continue;
            var manifest = _nodeRegistry.Resolve(node.TypeKey).Manifest;
            if (manifest.Kind != NodeKind.Trigger || manifest.IsManual) continue;

            activations.Add(new WorkflowActivationInput
            {
                TypeKey = node.TypeKey,
                Config = emptyConfig.Clone(),
                Enabled = true,
            });
        }

        return activations;
    }
}
