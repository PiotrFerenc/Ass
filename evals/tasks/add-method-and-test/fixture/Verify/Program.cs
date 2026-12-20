// Acceptance check for the task: calls StringTools.Truncate(string, int) through reflection so this project compiles
// before the method exists. Do not edit.
using System.Reflection;

var type = typeof(Lib.StringTools);
var method = type.GetMethod("Truncate", BindingFlags.Public | BindingFlags.Static, [typeof(string), typeof(int)]);
if (method is null) { Console.WriteLine("FAIL Truncate(string, int) not found"); return 1; }

string? Call(string s, int n) => (string?)method.Invoke(null, [s, n]);
var failures = 0;
void Check(string name, string? actual, string? expected)
{
    var ok = actual == expected;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}: '{actual}'");
    if (!ok) failures++;
}

Check("short string unchanged", Call("hello", 10), "hello");
Check("exact length unchanged", Call("hello", 5), "hello");
Check("long string cut with ellipsis", Call("hello world", 8), "hello...");
Check("tiny limit", Call("hello world", 3), "...");

return failures == 0 ? 0 : 1;
