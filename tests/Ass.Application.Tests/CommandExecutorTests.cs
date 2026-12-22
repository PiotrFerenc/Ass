using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Features.Build;
using Ass.Application.Features.Coverage;
using Ass.Application.Features.NuGet;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Tests;

/// <summary>The rules every shell-backed handler shares: paths, policy, timeout, output cap.</summary>
public class CommandExecutorTests
{
    private sealed class Root : IWorkspaceRoot
    {
        public string RootPath => "/ws";
        public Result<string> Resolve(string path) => path.Contains("outside") ? Result<string>.Fail("path.outside_root", "outside the workspace") : Result<string>.Ok("/ws/" + path);
        public string ToRelative(string absolutePath) => absolutePath["/ws/".Length..];
    }

    private sealed class RecordingPolicy : ICommandPolicy
    {
        public List<string> Asked { get; } = [];
        public CommandEvaluation Evaluate(string command) { Asked.Add(command); return new(CommandDecision.Allow); }
    }

    private static CommandExecutor Executor(FakeShell shell, CommandDecision decision = CommandDecision.Allow, AssSettings? settings = null, IWorkspaceRoot? root = null) =>
        new(shell, new FakePolicy(decision), new FakeSettings(settings ?? new AssSettings()), root);

    [Theory]
    [InlineData(CommandDecision.Allow, false, true)]
    [InlineData(CommandDecision.Allow, true, true)]
    [InlineData(CommandDecision.RequireApproval, false, false)]
    [InlineData(CommandDecision.RequireApproval, true, true)]
    [InlineData(CommandDecision.Deny, false, false)]
    [InlineData(CommandDecision.Deny, true, false)]
    public async Task Policy_decides_together_with_the_approval_of_the_call(CommandDecision decision, bool approved, bool runs)
    {
        var shell = new FakeShell();
        var r = await Executor(shell, decision).RunAsync(new CommandSpec("x") { Approved = approved }, default);
        Assert.Equal(runs, r.IsSuccess);
        Assert.Equal(runs ? 1 : 0, shell.Runs);
        if (!runs) Assert.Equal("command.denied", r.Error!.Code);
    }

    [Fact]
    public void A_command_is_not_approved_by_default() => Assert.False(new CommandSpec("x").Approved);

    [Fact]
    public async Task Any_path_outside_the_workspace_stops_the_command()
    {
        var shell = new FakeShell();
        var executor = Executor(shell, root: new Root());
        var refused = await executor.RunAsync(new CommandSpec("x") { Paths = ["src/A.csproj", "outside/B.csproj"] }, default);
        Assert.Equal("path.outside_root", refused.Error!.Code);
        Assert.Equal(0, shell.Runs);

        var inside = await executor.RunAsync(new CommandSpec("x") { Paths = [null, " ", " src/A.csproj "] }, default);
        Assert.Equal("/ws", inside.Value.Root);
        Assert.Equal(1, shell.Runs);
    }

    [Fact]
    public async Task Timeout_and_output_cap_come_from_the_command_or_the_settings_and_the_timeout_is_limited()
    {
        var shell = new FakeShell();
        var executor = Executor(shell, settings: new AssSettings { ShellTimeout = TimeSpan.FromMinutes(7), ShellMaxOutputBytes = 5000 });
        await executor.RunAsync(new CommandSpec("x"), default);
        Assert.Equal((TimeSpan.FromMinutes(7), 1024 * 1024), (shell.Last!.Timeout!.Value, shell.Last.MaxOutputBytes));
        await executor.RunAsync(new CommandSpec("x") { Timeout = TimeSpan.FromHours(5), MaxOutputBytes = null, WorkingDirectory = "src" }, default);
        Assert.Equal((CommandExecutor.MaxTimeout, 5000, "src"), (shell.Last.Timeout!.Value, shell.Last.MaxOutputBytes, shell.Last.WorkingDirectory));
    }

    [Fact]
    public async Task The_policy_judges_the_policy_command_while_the_full_command_runs()
    {
        var (shell, policy) = (new FakeShell(), new RecordingPolicy());
        await new CommandExecutor(shell, policy, new FakeSettings(new AssSettings())).RunAsync(new CommandSpec("dotnet test --extra") { PolicyCommand = "dotnet test" }, default);
        Assert.Equal(["dotnet test"], policy.Asked);
        Assert.Equal("dotnet test --extra", shell.Last!.Command);
    }

    [Theory]
    [InlineData(0, false, true)]
    [InlineData(1, false, false)]
    [InlineData(0, true, false)]
    public void Only_exit_code_zero_without_timeout_is_a_success(int exit, bool timedOut, bool expected) =>
        Assert.Equal(expected, new CommandRun(new ShellResult(exit, "", timedOut, false, TimeSpan.Zero), null).Succeeded);

    [Fact]
    public void Tail_is_null_for_blank_output_and_keeps_the_end_of_a_long_one()
    {
        static string? Tail(string output) => new CommandRun(new ShellResult(1, output, false, false, TimeSpan.Zero), null).Tail();
        Assert.Null(Tail(" \n"));
        Assert.Equal("short", Tail(" short\n"));
        Assert.Equal("..." + new string('b', 2000), Tail("aaa" + new string('b', 2000)));
    }

    [Fact]
    public async Task Read_only_tools_never_run_a_command_that_needs_approval()
    {
        var h = new TestHost(CommandDecision.RequireApproval);
        Error?[] errors =
        [
            (await h.Mediator.Send(new BuildProjectQuery())).Error,
            (await h.Mediator.Send(new RunTestsQuery())).Error,
            (await h.Mediator.Send(new ListTestsQuery())).Error,
            (await h.Mediator.Send(new PreviewFormatQuery(["a.cs"]))).Error,
            (await h.Mediator.Send(new CoverageRunQuery())).Error,
            (await h.Mediator.Send(new NuGetSearchQuery("Serilog"))).Error,
            (await h.Mediator.Send(new NuGetListOutdatedQuery())).Error,
        ];
        Assert.All(errors, e => Assert.Equal("command.denied", e?.Code));
        Assert.Equal(0, h.Shell.Runs);
    }
}
