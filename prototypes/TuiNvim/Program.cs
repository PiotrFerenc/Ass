// Prototype of "variant D" (nvim-like TUI) on Terminal.Gui 2.0 beta. Standalone: not part of Ass.slnx, no agent behind it.
// Keys: i = insert, Esc = normal, j/k = scroll, : = command line, Space = which-key, y/a/d/n = answer an approval, q = quit.
using Terminal.Gui.App;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using Attr = Terminal.Gui.Drawing.Attribute;

var p = Palette.TokyoNight;
using var app = Application.Create();
app.Init();

var ui = new Ui(app, p);
app.Run(ui.Window);

internal sealed record Palette(Color Bg, Color Bar, Color Card, Color Hunk, Color Line, Color Fg, Color Dim, Color Acc, Color Ok, Color Err, Color Info, Color Plan, Color Warn, Color Sel)
{
    public static readonly Palette TokyoNight = new(
        new(0x1A1B26), new(0x16161E), new(0x16161E), new(0x292E42), new(0x3B4261), new(0xC0CAF5), new(0x8089B3),
        new(0x7AA2F7), new(0x9ECE6A), new(0xF7768E), new(0x7DCFFF), new(0xBB9AF7), new(0xE0AF68), new(0x283457));
}

internal enum Mode { Normal, Insert, Command, Approval }

internal sealed class Ui
{
    private readonly IApplication _app;
    private readonly Palette _p;
    private readonly Label _tab, _chatHeader, _mode, _plan, _git, _right, _cmd;
    private readonly TextView _chat, _diff;
    private readonly TextField _input;
    private readonly FrameView _approval, _whichKey;
    private readonly ListView _files;
    private Mode _m = Mode.Normal;

    public Window Window { get; }

    private Scheme S(Color fg, Color bg) => new() { Normal = new Attr(fg, bg), Focus = new Attr(fg, bg), HotNormal = new Attr(fg, bg), HotFocus = new Attr(fg, bg), Disabled = new Attr(_p.Dim, bg) };

    public Ui(IApplication app, Palette p)
    {
        _app = app; _p = p;
        Window = new Window { Width = Dim.Fill(), Height = Dim.Fill(), BorderStyle = LineStyle.None, Title = "" };
        Window.SetScheme(S(p.Fg, p.Bg));

        // tabline
        _tab = new Label { X = 0, Y = 0, Width = Dim.Fill(), Height = 1, Text = " 1  sesja: walidacja zamówień   2  refaktoryzacja płatności   3  +" };
        _tab.SetScheme(S(p.Acc, p.Bar));

        // left: solution tree (ListView stands in for TreeView) + plan
        _files = new ListView { X = 0, Y = 1, Width = 30, Height = Dim.Fill(3) };
        _files.SetSource(new System.Collections.ObjectModel.ObservableCollection<string>([
            "  Ferenc.Shop", " ▾  src/Orders", "     OrderService.cs  M", "     OrderValidator.cs  A", " ▸  src/Catalog", " ▸  src/Payments", " ▸  tests", "",
            "  PLAN  2/4", " ✓ wywołania Create", " ✓ walidatory", " ▸ FluentValidation", " ○ testy"]));
        _files.SetScheme(S(p.Fg, p.Card));

        // center: conversation (a read-only buffer) + input line
        _chatHeader = new Label { X = 30, Y = 1, Width = Dim.Fill(), Height = 1, Text = " Ass · claude-sonnet-5.5                          31% ▮▮▮▯▯▯▯▯▯▯" };
        _chatHeader.SetScheme(S(p.Fg, p.Hunk));
        _chat = new TextView { X = 30, Y = 2, Width = Dim.Fill(), Height = Dim.Fill(5), ReadOnly = true, WordWrap = true };
        _chat.SetScheme(S(p.Fg, p.Bg));
        _chat.Text = "▌ Ty\nDodaj walidację do OrderService.Create i napisz testy.\n\n▌ Ass\nSprawdziłem 9 odwołań w 4 plikach.\n\n✓ find_references  9 w 4 plikach\n✓ get_diagnostics  0 błędów\n";
        _input = new TextField { X = 32, Y = Pos.AnchorEnd(4), Width = Dim.Fill(), Height = 1 };
        _input.SetScheme(S(p.Fg, p.Bg));
        var prompt = new Label { X = 30, Y = Pos.AnchorEnd(4), Text = " › " };
        prompt.SetScheme(S(p.Acc, p.Bg));

        // statusline + command line
        _mode = new Label { X = 0, Y = Pos.AnchorEnd(3), Width = 10, Height = 1, Text = " NORMAL " };
        _plan = new Label { X = 10, Y = Pos.AnchorEnd(3), Width = 8, Height = 1, Text = " PLAN " };
        _git = new Label { X = 18, Y = Pos.AnchorEnd(3), Width = 30, Height = 1, Text = "  main  +9 −2" };
        _right = new Label { X = 48, Y = Pos.AnchorEnd(3), Width = Dim.Fill(), Height = 1, Text = "cofanie #4   12,4k tok.   10:1 " };
        _cmd = new Label { X = 0, Y = Pos.AnchorEnd(2), Width = Dim.Fill(), Height = 1, Text = " Esc normalny · i pisanie · : komendy · Space skróty · q wyjście" };
        _mode.SetScheme(S(p.Bg, p.Plan));
        _plan.SetScheme(S(p.Bg, p.Warn));
        _git.SetScheme(S(p.Fg, p.Hunk));
        _right.SetScheme(S(p.Dim, p.Hunk));
        _cmd.SetScheme(S(p.Dim, p.Bg));

        // floating approval window
        _diff = new TextView { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill(2), ReadOnly = true };
        _diff.SetScheme(S(p.Fg, p.Card));
        _diff.Text = "@@ -14,8 +14,15 @@\n-        var order = Order.From(cmd);\n+        var check = await validator.ValidateAsync(cmd, ct);\n+        if (!check.IsValid) return Result<Order>.Fail(...);\n+        var order = Order.From(cmd);\n";
        var keys = new Label { X = 0, Y = Pos.AnchorEnd(1), Width = Dim.Fill(), Height = 1, Text = " y zatwierdź   a zawsze   d pełny diff   n odrzuć" };
        keys.SetScheme(S(p.Acc, p.Card));
        _approval = new FrameView { X = Pos.Center(), Y = 4, Width = 64, Height = 12, Title = "Zgoda · edit_file OrderService.cs", Visible = false };
        _approval.SetScheme(S(p.Acc, p.Card));
        _approval.Add(_diff, keys);

        _whichKey = new FrameView { X = Pos.AnchorEnd(34), Y = Pos.AnchorEnd(11), Width = 32, Height = 7, Title = "which-key  <leader>", Visible = false };
        _whichKey.SetScheme(S(p.Dim, p.Card));
        _whichKey.Add(new Label { X = 1, Y = 0, Text = "u  ➜ cofnij turę\nm  ➜ zmień model\nt  ➜ tryb plan/wykonanie\ns  ➜ sesje" });

        Window.Add(_tab, _files, _chatHeader, _chat, prompt, _input, _mode, _plan, _git, _right, _cmd, _approval, _whichKey);
        Window.KeyDown += OnKey;
        SetMode(Mode.Normal);
        _app.AddTimeout(TimeSpan.FromSeconds(2), () => { Request(); return false; });   // fake agent: asks for approval after 2 s
    }

    private void SetMode(Mode m)
    {
        _m = m;
        var (text, color) = m switch
        {
            Mode.Insert => (" INSERT ", _p.Ok), Mode.Command => (" COMMAND ", _p.Warn), Mode.Approval => (" APPROVE ", _p.Err), _ => (" NORMAL ", _p.Plan),
        };
        _mode.Text = text;
        _mode.SetScheme(S(_p.Bg, color));
        _whichKey.Visible = false;
        if (m == Mode.Insert) _input.SetFocus(); else Window.SetFocus();
        _cmd.Text = m switch
        {
            Mode.Insert => " -- INSERT --   Enter wysyła · Esc wraca do normalnego",
            Mode.Approval => " y zatwierdź · a zawsze · d pełny diff · n odrzuć",
            _ => " Esc normalny · i pisanie · : komendy · Space skróty · q wyjście",
        };
    }

    private void Request()
    {
        _app.Invoke(() =>
        {
            Append("● edit_file OrderService.cs  — czeka na zgodę");
            _approval.Visible = true;
            SetMode(Mode.Approval);
        });
    }

    private void Append(string line) { _chat.Text += line + "\n"; _chat.MoveEnd(); }

    private void OnKey(object? sender, Key e)
    {
        if (_m == Mode.Insert)
        {
            if (e == Key.Esc) { SetMode(Mode.Normal); e.Handled = true; }
            else if (e == Key.Enter)
            {
                var text = _input.Text.Trim();
                if (text.Length > 0) { Append("\n▌ Ty\n" + text); _input.Text = ""; Append("▌ Ass\n(prototyp: tu wpiąć agenta)"); }
                e.Handled = true;
            }
            return;
        }
        if (_m == Mode.Approval)
        {
            var answer = e.AsRune.Value switch { 'y' => "zatwierdzono", 'a' => "zatwierdzono (zawsze to narzędzie)", 'n' => "odrzucono", 'd' => "pełny diff (prototyp)", _ => null };
            if (answer is not null)
            {
                _approval.Visible = false; Append("✓ edit_file: " + answer); SetMode(Mode.Normal); e.Handled = true;
            }
            return;
        }
        if (_m == Mode.Command)
        {
            if (e == Key.Esc) SetMode(Mode.Normal);
            else if (e == Key.Enter)
            {
                var c = _cmd.Text.TrimStart(' ', ':').Trim();
                SetMode(Mode.Normal);
                if (c is "q" or "quit") _app.RequestStop();
                else if (c is "undo") Append("↺ cofnięto do punktu #4 (prototyp)");
                else _cmd.Text = $" nieznana komenda: {c}";
            }
            else if (e == Key.Backspace && _cmd.Text.Length > 2) _cmd.Text = _cmd.Text[..^1];
            else if (e.AsRune.Value >= 32) _cmd.Text += e.AsRune.ToString();
            e.Handled = true;
            return;
        }
        switch (e.AsRune.Value)
        {
            case 'i': SetMode(Mode.Insert); e.Handled = true; break;
            case ':': _cmd.Text = " :"; _m = Mode.Command; e.Handled = true; break;
            case ' ': _whichKey.Visible = !_whichKey.Visible; e.Handled = true; break;
            case 'j': _chat.NewKeyDownEvent(Key.CursorDown); e.Handled = true; break;
            case 'k': _chat.NewKeyDownEvent(Key.CursorUp); e.Handled = true; break;
            case 'q': _app.RequestStop(); e.Handled = true; break;
        }
        if (e == Key.Esc) SetMode(Mode.Normal);
    }
}
