using CodeSpace.Core.Services.Workflows.Templates;
using CodeSpace.Messages.Queries.Workflows;
using MediatR;

namespace CodeSpace.Core.Handlers.QueryHandlers.Workflows;

public sealed class ListWorkflowTemplatesQueryHandler : IRequestHandler<ListWorkflowTemplatesQuery, IReadOnlyList<WorkflowTemplateDto>>
{
    private readonly IWorkflowTemplateCatalog _catalog;

    public ListWorkflowTemplatesQueryHandler(IWorkflowTemplateCatalog catalog)
    {
        _catalog = catalog;
    }

    public Task<IReadOnlyList<WorkflowTemplateDto>> Handle(ListWorkflowTemplatesQuery request, CancellationToken cancellationToken) =>
        Task.FromResult(_catalog.ListTemplates());
}
