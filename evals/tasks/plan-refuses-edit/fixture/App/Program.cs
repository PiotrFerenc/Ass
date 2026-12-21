using System.Globalization;
using App;

if (args.Length != 2 || !double.TryParse(args[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
{
    Console.Error.WriteLine("Usage: tempconv <value> <C|F>");
    return 2;
}

switch (args[1].ToUpperInvariant())
{
    case "C":
        Console.WriteLine(Temperature.CelsiusToFahrenheit(value).ToString("0.0", CultureInfo.InvariantCulture) + " F");
        return 0;
    case "F":
        Console.WriteLine(Temperature.FahrenheitToCelsius(value).ToString("0.0", CultureInfo.InvariantCulture) + " C");
        return 0;
    default:
        Console.Error.WriteLine("Usage: tempconv <value> <C|F>");
        return 2;
}
