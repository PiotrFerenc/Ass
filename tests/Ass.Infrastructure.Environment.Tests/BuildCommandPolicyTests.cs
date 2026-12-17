using Ass.Application.Features.Build;
using Ass.Application.Features.NuGet;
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

public class NuGetCommandPolicyTests
{
    private static readonly CommandPolicy Policy = new(new AssSettings());

    [Fact]
    public void Generated_read_only_nuget_commands_are_allowed()
    {
        foreach (var cmd in new[]
        {
            NuGetCommands.Search("json serializer", 10, true), NuGetCommands.ListOutdated(null, false), NuGetCommands.ListOutdated("src/A/A.csproj", true),
            NuGetCommands.ListVulnerable("App.slnx", true),
        })
            Assert.Equal(CommandDecision.Allow, Policy.Evaluate(cmd).Decision);
    }

    [Fact]
    public void Add_package_is_never_auto_allowed_and_search_does_not_open_other_package_commands()
    {
        Assert.Equal(CommandDecision.RequireApproval, Policy.Evaluate(NuGetCommands.Add("A.csproj", "Foo", null, false)).Decision);
        Assert.Equal(CommandDecision.RequireApproval, Policy.Evaluate("dotnet package add Foo").Decision);
        Assert.Equal(CommandDecision.RequireApproval, Policy.Evaluate("dotnet package remove Foo").Decision);
        Assert.NotEqual(CommandDecision.Allow, Policy.Evaluate("dotnet package search Foo --source /tmp/feed").Decision);
        Assert.NotEqual(CommandDecision.Allow, Policy.Evaluate("dotnet package search Foo; rm x").Decision);
    }
}

public class EfCommandPolicyTests
{
    private static readonly CommandPolicy Policy = new(new AssSettings());

    [Theory]
    [InlineData("dotnet ef migrations list --no-color")]
    [InlineData("dotnet ef migrations list --project src/Data --startup-project src/Web --context App.Ctx --no-connect")]
    [InlineData("dotnet ef migrations script 0 Init --idempotent --no-color")]
    [InlineData("dotnet ef dbcontext info --project src/Data")]
    public void Read_only_ef_commands_are_allowed(string command) =>
        Assert.Equal(CommandDecision.Allow, Policy.Evaluate(command).Decision);

    [Theory]
    [InlineData("dotnet ef migrations add Init --verbose")]
    [InlineData("dotnet ef migrations remove")]
    [InlineData("dotnet ef database update")]
    [InlineData("dotnet ef database drop --force")]
    [InlineData("dotnet ef dbcontext scaffold x y")]
    public void Mutating_ef_commands_require_approval(string command) =>
        Assert.Equal(CommandDecision.RequireApproval, Policy.Evaluate(command).Decision);

    [Theory]
    [InlineData("dotnet ef migrations script --output out.sql")]
    [InlineData("dotnet ef migrations script -o out.sql")]
    [InlineData("dotnet ef migrations list --connection Server=x")]
    [InlineData("dotnet ef migrations list --project ../x")]
    [InlineData("dotnet ef migrations list; dotnet ef database update")]
    public void Risky_ef_arguments_are_not_auto_allowed(string command) =>
        Assert.NotEqual(CommandDecision.Allow, Policy.Evaluate(command).Decision);
}
