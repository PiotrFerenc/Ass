using Lib;

var failures = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    if (!ok) failures++;
}

Check("Capitalize hello", StringTools.Capitalize("hello") == "Hello");
Check("Capitalize empty", StringTools.Capitalize("") == "");

return failures == 0 ? 0 : 1;
