using CodeSpace.Messages.Queries.Workflows;

namespace CodeSpace.Core.Services.Workflows.Templates;

public interface IWorkflowTemplateCatalog
{
    IReadOnlyList<WorkflowTemplateDto> ListTemplates();
    WorkflowTemplateDescriptor? Get(string templateId);
}
