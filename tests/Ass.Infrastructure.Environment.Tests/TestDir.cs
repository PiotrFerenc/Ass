namespace Ass.Infrastructure.Environment.Tests;

internal sealed class TestDir : IDisposable
{
    public string Path { get; }
    public string Root { get; }
    public string Outside { get; }

    public TestDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ass-env-" + Guid.NewGuid().ToString("N"));
        Root = System.IO.Path.Combine(Path, "root");
        Outside = System.IO.Path.Combine(Path, "outside");
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Outside);
        Path = System.IO.Path.GetFullPath(Path);
    }

    public string InRoot(string rel) => System.IO.Path.Combine(Root, rel);
    public void Write(string rel, string content) { var p = InRoot(rel); Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!); File.WriteAllText(p, content); }
    public WorkspaceRoot Workspace() => new(Root);
    public FileSystemService Fs() => new(Workspace());

    public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
}
