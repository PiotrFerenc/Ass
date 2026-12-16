// Prototype of "variant E" (minimal): one narrow column, no frames, one status line, approval inline in the stream.
// Standalone (not in Ass.slnx); a scripted fake agent stands in for the real one.
//   dotnet run --project prototypes/TuiMinimal [-- light|dark]
using Spectre.Console;

var light = args.Contains("light");
var t = light
    ? new Theme(Fg: "#1F1F23", Dim: "#6B6B73", Line: "#E4E4DE", Acc: "#9A5B00", Ok: "#1F7A45", Err: "#B3261E", AddBg: "#E6F2EA", DelBg: "#F8E5E3")
    : new Theme(Fg: "#D8D8DC", Dim: "#8A8A93", Line: "#2A2A31", Acc: "#E8B86B", Ok: "#8FC9A0", Err: "#E88A8A", AddBg: "#1F2B24", DelBg: "#2E2022");

const int Width = 76;
string Pad(string s) => s.Length >= Width ? s : s + new string(' ', Width - s.Length);
void Line(string markup = "") => AnsiConsole.MarkupLine("  " + markup);
async Task Stream(string text, string color, int msPerChar = 8)
{
    AnsiConsole.Markup("  ");
    foreach (var ch in text) { AnsiConsole.Markup($"[{color}]{Markup.Escape(ch.ToString())}[/]"); await Task.Delay(msPerChar); }
    AnsiConsole.WriteLine();
}
void Status(string s) { Line($"[{t.Dim}]{Markup.Escape(s)}[/]"); }

AnsiConsole.WriteLine();
Line($"[{t.Dim}]Ferenc.Shop.slnx · main[/]");
AnsiConsole.WriteLine();

var model = "sonnet-5.5"; var ctx = 31; var checkpoint = 4;
while (true)
{
    Line($"[{t.Line}]{new string('─', Width)}[/]");
    AnsiConsole.Markup($"  [{t.Acc}]›[/] ");
    var input = Console.ReadLine() ?? "/q";
    if (input is "/q" or "/quit" or "q") break;
    if (string.IsNullOrWhiteSpace(input)) continue;
    if (input == "/undo") { Line($"[{t.Dim}]↺ cofnięto do punktu #{checkpoint}[/]"); continue; }
    if (input.StartsWith('/')) { Line($"[{t.Dim}]komendy: /undo /model /mode /sessions /q[/]"); continue; }

    AnsiConsole.WriteLine();
    await Stream("Sprawdzę, jak serwis jest używany, a potem dopiszę walidację.", t.Fg);
    AnsiConsole.WriteLine();
    foreach (var (name, info) in new[] { ("find_references", "9 w 4 plikach"), ("get_diagnostics", "0 błędów") })
    {
        await AnsiConsole.Status().Spinner(Spinner.Known.Dots).SpinnerStyle(Style.Parse(t.Acc)).StartAsync($"[{t.Dim}]{name}[/]", _ => Task.Delay(500));
        Line($"[{t.Dim}]· {name}  {info}[/]");
    }
    AnsiConsole.WriteLine();

    // approval, inline in the stream
    Line($"[bold {t.Fg}]edit_file[/] [{t.Dim}]OrderService.cs[/]  [{t.Ok}]+3[/] [{t.Err}]−1[/]");
    Line($"[{t.Err} on {t.DelBg}]{Markup.Escape(Pad("−        var order = Order.From(cmd);"))}[/]");
    foreach (var add in new[] { "+        var check = await validator.ValidateAsync(cmd, ct);", "+        if (!check.IsValid) return Result<Order>.Fail(…);", "+        var order = Order.From(cmd);" })
        Line($"[{t.Ok} on {t.AddBg}]{Markup.Escape(Pad(add))}[/]");
    Line($"[bold {t.Acc}]y[/] [{t.Dim}]zatwierdź[/]   [bold {t.Acc}]a[/] [{t.Dim}]zawsze[/]   [bold {t.Acc}]d[/] [{t.Dim}]cały diff[/]   [bold {t.Acc}]n[/] [{t.Dim}]odrzuć[/]");
    char key;
    do { key = char.ToLowerInvariant(Console.ReadKey(intercept: true).KeyChar); } while (key is not ('y' or 'a' or 'd' or 'n'));
    AnsiConsole.WriteLine();
    if (key is 'y' or 'a')
    {
        checkpoint++;
        Line($"[{t.Ok}]✓[/] [{t.Dim}]edit_file zapisany · punkt cofania #{checkpoint}[/]");
        AnsiConsole.WriteLine();
        await Stream("Gotowe: walidacja dodana. Testy dopiszę w następnym kroku.", t.Fg);
    }
    else if (key == 'd') Line($"[{t.Dim}](prototyp) tu pełny diff w pagerze[/]");
    else Line($"[{t.Err}]✗[/] [{t.Dim}]odrzucono[/]");
    ctx = Math.Min(99, ctx + 4);
    AnsiConsole.WriteLine();
    Status($"{model} · plan · {ctx}% · cofanie #{checkpoint} · / komendy");
}
internal sealed record Theme(string Fg, string Dim, string Line, string Acc, string Ok, string Err, string AddBg, string DelBg);
