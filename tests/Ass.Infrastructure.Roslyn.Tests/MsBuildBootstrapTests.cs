using Ass.Infrastructure.Roslyn.Workspace;

namespace Ass.Infrastructure.Roslyn.Tests;

[Collection(nameof(ProcessEnvironmentCollection))]
public class MsBuildBootstrapTests
{
    /// <summary>
    /// A leaked variable would force our SDK on every process started afterwards, such as the user's own "dotnet build". The state is
    /// compared with the one before, not with "unset": "dotnet test" sets some of these variables for the test host itself.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Registration_PutsTheEnvironmentBack_AlsoWhenItFails(bool fails)
    {
        static string?[] Values() => MsBuildBootstrap.LocatorVariables.Select(Environment.GetEnvironmentVariable).ToArray();
        var before = Values();
        void Register()
        {
            foreach (var name in MsBuildBootstrap.LocatorVariables) { Environment.SetEnvironmentVariable(name, "/other/sdk"); }
            if (fails) { throw new InvalidOperationException("no SDK"); }
        }

        if (fails) { Assert.Throws<InvalidOperationException>(() => MsBuildBootstrap.KeepingEnvironment(Register)); }
        else { MsBuildBootstrap.KeepingEnvironment(Register); }

        Assert.Equal(before, Values());
    }
}

/// <summary>The test changes variables of the whole process, which tests that start "dotnet" at the same time would inherit.</summary>
[CollectionDefinition(nameof(ProcessEnvironmentCollection), DisableParallelization = true)]
public class ProcessEnvironmentCollection;
