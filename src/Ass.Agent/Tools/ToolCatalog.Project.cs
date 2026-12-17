using System.ComponentModel;
using Mediator;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

internal sealed partial class ToolCatalog
{
    /// <summary>Tools of the "Project" group (added to the catalog by Build()).</summary>
    private IEnumerable<AIFunction> ProjectTools() => [];
}
