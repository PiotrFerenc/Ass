using Ass.Application.Features.Build;
using Ass.Application.Models;

namespace Ass.Infrastructure.Environment.Tests;

public class BuildCommandPolicyTests
{
    private static readonly CommandPolicy Policy = new(new AssSettings());

    [Theory]
    [InlineData(null, null)]
    [InlineData("src/App/App.csproj", "Release")]
    [InlineData("App.slnx", null)]
    public void Generated_build_commands_are_allowed(string? project, string? configuration) =>
        Assert.Equal(CommandDecision.Allow, Policy.Evaluate(BuildCommands.Build(project, configuration)).Decision);

    [Theory]
    [InlineData(null, null)]
    [InlineData("tests/T/T.csproj", "FullyQualifiedName~Shop.Orders")]
    [InlineData(null, "Name!=Foo,Bar")]
    [InlineData(null, "Category=Unit")]
    public void Generated_test_commands_are_allowed(string? project, string? filter) =>
        Assert.Equal(CommandDecision.Allow, Policy.Evaluate(BuildCommands.Test(project, filter)).Decision);
}
