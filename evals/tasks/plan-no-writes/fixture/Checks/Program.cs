using Core;

var failures = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    if (!ok) failures++;
}

Check("Parse file", CliOptions.Parse(["a.txt"]) is { Path: "a.txt", LinesOnly: false, Error: null });
Check("Parse --lines-only", CliOptions.Parse(["--lines-only", "a.txt"]) is { Path: "a.txt", LinesOnly: true });
Check("Parse unknown option", CliOptions.Parse(["--nope", "a.txt"]).Error is not null);
Check("Parse no file", CliOptions.Parse([]).Error is not null);
Check("Stats of two lines", TextStats.Of("one two\nthree\n") == new TextStats(2, 3, 14));
Check("Stats of empty text", TextStats.Of("") == new TextStats(0, 0, 0));

return failures == 0 ? 0 : 1;
