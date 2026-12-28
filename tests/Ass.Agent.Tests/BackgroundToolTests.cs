using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Application.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tests;

public class BackgroundToolTests
{
    [Fact]
    public async Task Start_output_and_stop_reach_the_port_and_report_the_state()
    {
        using var host = new ToolHost();
        Assert.StartsWith("p1 running\nNow listening", await host.Call("shell_start", ("command", "dotnet run"), ("working_directory", "Api")));
        host.Background.Next = new(new BackgroundProcess("p1", "x", false, 3, DateTimeOffset.UnixEpoch), "", 7, false);
        var output = await host.Call("shell_output", ("id", "p1"), ("wait_seconds", 5), ("until", "ready"));
        Assert.Contains("p1 ended with exit code 3 (7 older characters dropped) (the text to wait for did not appear)", output);
        Assert.Contains("(no new output)", output);
        await host.Call("shell_stop", ("id", "p1"));
        Assert.Equal(["start dotnet run in Api", "read p1 1", "read p1 5 ready", "stop p1"], host.Background.Log);
        Assert.Equal(1, host.Checkpoints.Created);   // starting a command can change files
    }

    [Fact]
    public async Task Without_an_id_the_processes_are_listed_and_a_senseless_wait_is_refused()
    {
        using var host = new ToolHost();
        Assert.Contains("No background processes.", await host.Call("shell_output"));
        host.Background.Processes.Add(new("p2", "npm start", true, null, DateTimeOffset.UnixEpoch));
        Assert.Contains("p2 running: npm start", await host.Call("shell_output"));
        Assert.StartsWith("ERROR [validation.invalid]", await host.Call("shell_output", ("id", "p2"), ("wait_seconds", 9999)));
    }

    [Fact]
    public async Task Starting_needs_approval_a_denied_command_is_refused_and_plan_mode_blocks_it()
    {
        using var host = new ToolHost();
        Assert.IsType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == "shell_start"));
        Assert.All(["shell_output", "shell_stop"], n => Assert.IsNotType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == n)));
        host.Policy.Decide = _ => CommandDecision.Deny;
        Assert.StartsWith("ERROR [command.denied]", await host.Call("shell_start", ("command", "sudo x")));
        Assert.Empty(host.Background.Log);
        Assert.StartsWith("Blocked: 'shell_start'", new PlanModeGuard(null!).Reject("shell_start", new Dictionary<string, object?> { ["command"] = "ls" }));
        Assert.Equal("npm start", await host.Services.GetRequiredService<IApprovalPreviewProvider>().GetDiffAsync("shell_start", new Dictionary<string, object?> { ["command"] = "npm start" }, default));
        Assert.False(new ShellApprovalAutoResolver(host.Policy).ShouldSkipPrompt("shell_start", new Dictionary<string, object?> { ["command"] = "ls" }));
    }
}
