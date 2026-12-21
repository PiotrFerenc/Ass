# tempconv

Converts temperatures between Celsius and Fahrenheit.

```
dotnet run --project App -- 21.5 C
dotnet run --project App -- 70 F
```

The first argument is the value, the second one the unit it is given in. The result is printed in the other unit, rounded to one
decimal place. The program exits with code 2 when the argumnets are not valid.
