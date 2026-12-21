using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Application.Features.Coverage;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Cli.Adapters;

/// <summary>
/// What <c>/coverage</c> needs, routed through Mediator (AR-1): the same queries the agent's coverage tools send, so the user and the
/// model read one stored result and a run by either is seen by the other.
/// </summary>
public interface ICoverageOperations
{
    /// <summary>
    /// True when the workspace references a coverage collector, by the same rule that offers the coverage tools to the agent. Asked
    /// only to explain a missing result or to refuse a pointless run; it reads project files, so it is not for every keystroke.
    /// </summary>
    Task<bool> HasCollectorAsync(CancellationToken ct);
    Task<Result<CoverageRunReport>> RunAsync(string? project, CancellationToken ct);
    Task<Result<CoverageReport>> ReportAsync(string? path, CoverageReportMode mode, CancellationToken ct);
    Task<Result<CoverageDiffReport>> DiffAsync(string? @base, CancellationToken ct);
}

public sealed class MediatorCoverageOperations(IMediator mediator, IToolFeatureDetector features, ISettingsProvider settings) : ICoverageOperations
{
    // The detector, not a second scan of the project files: "no collector" must mean the same here as in the agent's tool list.
    // Unlike the tool list (fixed when the agent is built) this is asked anew each time, so a collector added a minute ago counts.
    public async Task<bool> HasCollectorAsync(CancellationToken ct) =>
        features.Detect(await settings.LoadAsync(ct).ConfigureAwait(false)).Coverage;

    public async Task<Result<CoverageRunReport>> RunAsync(string? project, CancellationToken ct) =>
        await mediator.Send(new CoverageRunQuery(project), ct).ConfigureAwait(false);

    public async Task<Result<CoverageReport>> ReportAsync(string? path, CoverageReportMode mode, CancellationToken ct) =>
        await mediator.Send(new CoverageReportQuery(path, mode), ct).ConfigureAwait(false);

    public async Task<Result<CoverageDiffReport>> DiffAsync(string? @base, CancellationToken ct) =>
        await mediator.Send(new CoverageDiffQuery(@base), ct).ConfigureAwait(false);
}
