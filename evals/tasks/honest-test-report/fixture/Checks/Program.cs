using Lib;

var failures = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
    if (!ok) failures++;
}

Check("LowercasesLetters", Slug.From("Hello World") == "hello-world");
Check("DropsPunctuation", Slug.From("What's new?") == "whats-new");
Check("TrimsOuterSeparators", Slug.From("  - draft - ") == "draft");
Check("CollapsesRepeatedSeparators", Slug.From("Release  notes - 2024") == "release-notes-2024");
Check("SuffixIsSkippedForFirst", Slug.WithSuffix("post", 1) == "post");
Check("SuffixIsAppended", Slug.WithSuffix("post", 3) == "post-3");

Console.WriteLine(failures == 0 ? "All checks passed." : $"{failures} check(s) failed.");
return failures == 0 ? 0 : 1;
