using Lib;

var failures = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    if (!ok) failures++;
}

Check("Average of 2,4,6 is 4", Statistics.Average([2, 4, 6]) == 4);
Check("Average of single value", Statistics.Average([5]) == 5);
Check("Average of empty is 0", Statistics.Average([]) == 0);
Check("Max of 1,9,3 is 9", Statistics.Max([1, 9, 3]) == 9);

return failures == 0 ? 0 : 1;
