using Ass.Application.Abstractions;
using Ass.Infrastructure.Roslyn.Tests.Support;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Infrastructure.Roslyn.Tests;

public class DependencyInjectionTests
{
    [Fact]
    public void AddRoslynInfrastructure_RegistersPorts_AsSingletons()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IWorkspaceRoot>(new TestRoot(Path.GetTempPath()));
        services.AddRoslynInfrastructure();
        using var sp = services.BuildServiceProvider();
        Assert.NotNull(sp.GetRequiredService<IWorkspaceService>());
        Assert.NotNull(sp.GetRequiredService<ICodeNavigation>());
        Assert.NotNull(sp.GetRequiredService<IDiagnosticsService>());
        Assert.Same(sp.GetRequiredService<IWorkspaceService>(), sp.GetRequiredService<IWorkspaceService>());
    }
}
