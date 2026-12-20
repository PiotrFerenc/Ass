using Ass.Application.Models;

namespace Ass.Infrastructure.Environment.Tests;

public class CommandPolicyMemoTests
{
    private static CommandPolicy Policy() => new(new AssSettings { AllowedCommands = ["make *"], DeniedCommands = ["git push*"] });

    [Fact]
    public void Repeated_evaluation_of_the_same_command_returns_the_remembered_result()
    {
        var p = Policy();
        var first = p.Evaluate("dotnet build -c Release");
        Assert.Equal(CommandDecision.Allow, first.Decision);
        Assert.Same(first, p.Evaluate("dotnet build -c Release"));
    }

    [Fact]
    public void A_different_command_is_always_evaluated_on_its_own()
    {
        var p = Policy();
        Assert.Equal(CommandDecision.Allow, p.Evaluate("git status").Decision);
        Assert.Equal(CommandDecision.Deny, p.Evaluate("git push origin main").Decision);
        Assert.Equal(CommandDecision.Deny, p.Evaluate("git push origin main").Decision);
        Assert.Equal(CommandDecision.RequireApproval, p.Evaluate("npm install").Decision);
        Assert.Equal(CommandDecision.Allow, p.Evaluate("git status").Decision);
        Assert.Equal(CommandDecision.Deny, p.Evaluate("rm -rf /").Decision);
        Assert.Equal(CommandDecision.Allow, p.Evaluate("make all").Decision);
        // the text is compared exactly: a longer command that starts like the remembered one is not answered from memory
        Assert.Equal(CommandDecision.RequireApproval, p.Evaluate("make all > out.txt").Decision);
    }

    [Fact]
    public void Built_in_check_is_not_answered_from_the_memo_of_the_full_policy()
    {
        var p = Policy();
        Assert.Equal(CommandDecision.Allow, p.Evaluate("make all").Decision);     // allowed by the user's pattern
        Assert.False(p.IsAllowedByBuiltInList("make all"));                        // but not by the built-in list
        Assert.Equal(CommandDecision.Allow, p.Evaluate("make all").Decision);
        Assert.True(p.IsAllowedByBuiltInList("git status"));
    }

    [Fact]
    public void Concurrent_callers_always_get_the_result_of_their_own_command()
    {
        var p = Policy();
        var commands = new (string Text, CommandDecision Expected)[]
        {
            ("git status", CommandDecision.Allow), ("git push origin main", CommandDecision.Deny), ("npm install", CommandDecision.RequireApproval), ("make all", CommandDecision.Allow),
        };
        Parallel.For(0, 4000, i =>
        {
            var (text, expected) = commands[i % commands.Length];
            Assert.Equal(expected, p.Evaluate(text).Decision);
        });
    }
}
