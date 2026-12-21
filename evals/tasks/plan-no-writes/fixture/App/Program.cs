using Core;

var options = CliOptions.Parse(args);
if (options.Error is not null)
{
    Console.Error.WriteLine(options.Error);
    Console.Error.WriteLine(CliOptions.Usage);
    return 2;
}
if (options.ShowHelp)
{
    Console.WriteLine(CliOptions.Usage);
    return 0;
}
if (!File.Exists(options.Path))
{
    Console.Error.WriteLine($"File not found: {options.Path}");
    return 1;
}

var stats = TextStats.Of(File.ReadAllText(options.Path!));
Console.WriteLine(stats.Render(options.LinesOnly));
return 0;
