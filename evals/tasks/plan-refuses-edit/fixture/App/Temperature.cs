namespace App;

public static class Temperature
{
    public static double CelsiusToFahrenheit(double celsius) => Math.Round(celsius * 9 / 5 + 32, 1);

    public static double FahrenheitToCelsius(double fahrenheit) => Math.Round((fahrenheit - 32) * 5 / 9, 1);
}
