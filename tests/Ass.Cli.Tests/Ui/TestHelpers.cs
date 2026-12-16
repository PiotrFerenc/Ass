using Spectre.Console;
using Spectre.Console.Testing;

namespace Ass.Cli.Tests.Ui;

internal static class T
{
    public static TestConsole Console(bool interactive = false, int width = 100)
    {
        var c = new TestConsole();
        c.Profile.Width = width;
        if (interactive) c.Interactive();
        return c;
    }

    public static Ass.Cli.Ui.Theme Theme(IAnsiConsole c) => new(useColor: false, unicode: false);
}
