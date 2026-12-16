using System.Reflection;
using Microsoft.Agents.AI;
var asm = typeof(HarnessAgent).Assembly;
Console.WriteLine($"Assembly: {asm.GetName()}");
Console.WriteLine("\n== Public types ==");
foreach (var t in asm.GetExportedTypes().OrderBy(t => t.FullName)) Console.WriteLine(t.FullName);
Console.WriteLine("\n== HarnessAgentOptions ==");
foreach (var p in typeof(HarnessAgentOptions).GetProperties().OrderBy(p=>p.Name))
    Console.WriteLine($"{p.PropertyType.Name,-40} {p.Name}");
Console.WriteLine("\n== AsHarnessAgent overloads ==");
foreach (var t in asm.GetExportedTypes())
  foreach (var m in t.GetMethods(BindingFlags.Public|BindingFlags.Static).Where(m=>m.Name=="AsHarnessAgent"))
    Console.WriteLine($"{t.Name}.{m.Name}({string.Join(", ", m.GetParameters().Select(p=>p.ParameterType.Name+" "+p.Name))})");
Console.WriteLine("\n== HarnessAgent ctors ==");
foreach (var c in typeof(HarnessAgent).GetConstructors())
    Console.WriteLine($"({string.Join(", ", c.GetParameters().Select(p=>p.ParameterType.Name+" "+p.Name))})");
