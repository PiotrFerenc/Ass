using System.ComponentModel;
using Ass.Application.Features.Files;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

/// <summary>Batch reading: read_files, several files or ranges in one call.</summary>
internal sealed partial class ToolCatalog
{
    private IEnumerable<AIFunction> ReadingTools() =>
    [
        Fn(ToolNames.ReadFiles, "read_file for several files or ranges in one call, sharing one output limit. A failed entry does not affect the others.", ReadFiles),
    ];

    private async Task<string> ReadFiles([Description("At most 20 entries.")] ReadItem[] files, CancellationToken ct = default)
    {
        var ranges = ReadBatch.Ranges(files);
        return Render(await mediator.Send(new ReadFilesQuery(ranges), ct), r => ToolOutput.Files(ranges, r));
    }
}
