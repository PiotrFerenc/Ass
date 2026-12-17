using Ass.Application.Features.Ef;

namespace Ass.Application.Tests;

public class EfOutputParserTests
{
    [Fact]
    public void Parses_applied_and_pending_migrations_ignoring_noise()
    {
        const string output = "Build started...\nBuild succeeded.\n20240101120000_InitialCreate\n20240215083000_AddOrders\n20240301000000_AddIndex (Pending)\n";
        var r = EfOutputParser.ParseMigrations(output, stateKnown: true);
        Assert.Equal(3, r.Count);
        Assert.Equal(new EfMigrationEntry("20240101120000_InitialCreate", true), r[0]);
        Assert.True(r[1].Applied);
        Assert.Equal(new EfMigrationEntry("20240301000000_AddIndex", false), r[2]);
    }

    [Fact]
    public void Offline_listing_has_unknown_state_and_prefix_output_is_accepted()
    {
        var r = EfOutputParser.ParseMigrations("data:\t20240101120000_Init\r\ndata:\t20240102120000_Two (Pending)\r\n", stateKnown: false);
        Assert.Equal(2, r.Count);
        Assert.All(r, m => Assert.Null(m.Applied));
    }

    [Fact]
    public void Empty_output_gives_no_migrations() => Assert.Empty(EfOutputParser.ParseMigrations("Build started...\nBuild succeeded.\n", true));

    [Fact]
    public void Detects_missing_tool()
    {
        Assert.True(EfOutputParser.IsToolMissing("Could not execute because the specified command or file was not found.\nPossible reasons for this include:"));
        Assert.True(EfOutputParser.IsToolMissing("No executable found matching command \"dotnet-ef\""));
        Assert.False(EfOutputParser.IsToolMissing("A connection was successfully established with the server"));
    }

    [Fact]
    public void Parses_written_files_applied_and_removed_migrations()
    {
        const string add = "Build started...\nWriting migration to '/ws/src/Data/Migrations/20240401_AddX.cs'.\nWriting migration metadata to '/ws/src/Data/Migrations/20240401_AddX.Designer.cs'.\nWriting model snapshot to '/ws/src/Data/Migrations/ShopContextModelSnapshot.cs'.\nDone.";
        Assert.Equal(3, EfOutputParser.ParseWrittenFiles(add).Count);
        Assert.Equal(["20240401_AddX", "20240402_Y"], EfOutputParser.ParseApplied("Applying migration '20240401_AddX'.\nApplying migration '20240402_Y'.\nDone."));
        Assert.Equal("20240401_AddX", EfOutputParser.ParseRemoved("Removing migration '20240401_AddX'.\nReverting model snapshot.\nDone."));
        Assert.Null(EfOutputParser.ParseRemoved("Done."));
    }

    [Fact]
    public void Extracts_sql_without_build_chatter()
    {
        var sql = EfOutputParser.ExtractSql("Build started...\nBuild succeeded.\n\nCREATE TABLE [A] (Id int);\nGO\n\nDone.\n");
        Assert.Equal("CREATE TABLE [A] (Id int);\nGO", sql);
    }

    [Fact]
    public void Parses_db_info_and_redacts_secrets()
    {
        var info = EfOutputParser.ParseDbInfo("Provider name: Microsoft.EntityFrameworkCore.SqlServer\nDatabase name: Shop\nData source: tcp:db.example.com;Password=hunter2;User Id=sa\nOptions: None");
        Assert.Equal(4, info.Count);
        var ds = info.Single(i => i.Key == "Data source").Value;
        Assert.DoesNotContain("hunter2", ds);
        Assert.DoesNotContain("sa", ds.Replace("tcp:", ""));
    }

    [Theory]
    [InlineData("Server=x;Database=d;Password=s3cret;Trusted=true", "s3cret")]
    [InlineData("Host=h;Username=u;Pwd=\"a;b\";", "a;b")]
    [InlineData("postgres://admin:topsecret@host/db", "topsecret")]
    [InlineData("User ID=bob;Server=x", "bob")]
    [InlineData("AccountKey=abc123==;Endpoint=x", "abc123")]
    public void Redact_removes_credentials(string text, string secret)
    {
        var r = EfOutputParser.Redact(text);
        Assert.DoesNotContain(secret, r);
        Assert.Contains("***", r);
    }

    [Fact]
    public void Redact_keeps_ordinary_text() => Assert.Equal("Applying migration 'X'.", EfOutputParser.Redact("Applying migration 'X'."));
}

public class EfCommandsTests
{
    [Theory]
    [InlineData("AddOrderTotal", true)]
    [InlineData("_x1", true)]
    [InlineData("", false)]
    [InlineData("1Bad", false)]
    [InlineData("a b", false)]
    [InlineData("a;rm", false)]
    [InlineData("-x", false)]
    [InlineData("a/b", false)]
    public void Migration_name_validation(string name, bool ok) => Assert.Equal(ok, EfCommands.ValidateMigrationName(name) is null);

    [Theory]
    [InlineData("0", true)]
    [InlineData("20240101_Init", true)]
    [InlineData("--force", false)]
    [InlineData("a b", false)]
    public void Migration_ref_validation(string v, bool ok) => Assert.Equal(ok, EfCommands.ValidateMigrationRef(v, "to") is null);

    [Fact]
    public void Request_validation_rejects_bad_paths_and_context()
    {
        Assert.NotNull(new ListMigrationsQuery("../x").Validate());
        Assert.NotNull(new ListMigrationsQuery("a.csproj", "/abs").Validate());
        Assert.NotNull(new ListMigrationsQuery(null, null, "Ctx; ls").Validate());
        Assert.Null(new ListMigrationsQuery("src/Data/Data.csproj", "src/Web", "App.ShopContext").Validate());
        Assert.NotNull(new AddMigrationCommand("bad name").Validate());
    }

    [Fact]
    public void Command_lines()
    {
        Assert.Equal("dotnet ef migrations list --project src/D --startup-project src/W --context C --no-connect --no-color", EfCommands.List("src/D", "src/W", "C", true));
        Assert.Equal("dotnet ef migrations script 0 Init --idempotent --no-color", EfCommands.Script(null, "Init", null, null, null));
        Assert.Equal("dotnet ef migrations script --idempotent --no-color", EfCommands.Script(null, null, null, null, null));
        Assert.Equal("dotnet ef database update 0 --no-color", EfCommands.Update("0", null, null, null));
        Assert.Equal("dotnet ef migrations add X --verbose --no-color", EfCommands.Add("X", null, null, null));
    }
}
