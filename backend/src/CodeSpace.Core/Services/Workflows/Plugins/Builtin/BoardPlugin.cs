using CodeSpace.Core.Services.Workflows.Nodes.Builtin;

namespace CodeSpace.Core.Services.Workflows.Plugins.Builtin;

/// <summary>
/// AI Board workflow nodes (<c>board.*</c>). Auto-discovered by <c>CodeSpaceModule</c>'s
/// <see cref="IPluginModule"/> scan — one operation per node, matching <see cref="GitProvidersPlugin"/>.
/// </summary>
public sealed class BoardPlugin : IPluginModule
{
    public string Name => "AI Board";

    public IReadOnlyList<Type> Nodes { get; } = new[]
    {
        typeof(BoardCreateCardNode),
        typeof(BoardUpdateCardNode),
        typeof(BoardListCardsNode),
        typeof(BoardCommentCardNode),
        typeof(BoardAssignCardNode),
        typeof(BoardSetStatusNode),
        typeof(BoardArchiveCardNode),
        typeof(BoardWaitCardNode),
    };

    public IReadOnlyList<Type> RunSourceMatchers { get; } = Array.Empty<Type>();

    public IReadOnlyList<Type> AuxiliaryServices { get; } = Array.Empty<Type>();
}
