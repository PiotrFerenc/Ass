# TuiMinimal: prototype of design variant E

Minimal Spectre.Console UI: one narrow column, no frames, one status line, approval inline in the stream.
Standalone (not in `Ass.slnx`); a scripted fake agent stands in for the real one.

    dotnet run --project prototypes/TuiMinimal            # dark
    dotnet run --project prototypes/TuiMinimal -- light   # light

Type a message (Enter), answer the approval with `y` / `a` / `d` / `n`. `/undo`, `/q` to quit.
