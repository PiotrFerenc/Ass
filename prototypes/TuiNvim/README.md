# TuiNvim: prototype of design variant D

nvim-style TUI on Terminal.Gui 2.0 (beta.21). Standalone: not in `Ass.slnx`, no agent behind it
(a timer fakes a tool call that asks for approval).

    dotnet run --project prototypes/TuiNvim

Keys: `i` insert · `Esc` normal · `j`/`k` scroll · `:` command line (`:q`, `:undo`) · `Space` which-key ·
`y`/`a`/`d`/`n` answer the approval · `q` quit.
