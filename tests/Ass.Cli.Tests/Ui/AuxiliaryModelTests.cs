using Ass.Agent.Providers;
using Ass.Application.Models;
using Ass.Cli.Adapters;
using Ass.Cli.Tests.App;
using Ass.Cli.Ui.Commands;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;

namespace Ass.Cli.Tests.Ui;

public class AuxiliaryModelTests
{
    private sealed class RecordingFactory : IChatClientFactory
    {
        public List<string?> Models { get; } = [];
        public Result<IChatClient> Create(AssSettings s) { Models.Add(s.Model); return Result<IChatClient>.Ok(new EchoChatClient("fix: handle empty input")); }
    }

    [Theory]
    [InlineData(null, "main")]
    [InlineData("small", "small")]
    public async Task Commit_message_generator_requests_the_auxiliary_model(string? aux, string expected)
    {
        var factory = new RecordingFactory();
        var gen = new ModelCommitMessageGenerator(factory, new FakeSettings(new AssSettings { Model = "main", AuxiliaryModel = aux }));
        var msg = await gen.GenerateAsync("diff", [new GitStatusEntry("a.cs", "M")], CancellationToken.None);
        Assert.Equal("fix: handle empty input", msg);
        Assert.Equal([expected], factory.Models);
    }
}
