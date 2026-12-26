// Runs the tests marked [Category("Fast")] without Unity. They live in the EditMode tests' assembly, so Unity's Test Runner runs them too. They may
// use engine types that are plain C# (Vector3, Color32, Mathf, AnimationCurve is not) and nothing that calls into the engine.
// Usage: dotnet run --project Tests/Fast~ -- <folder with the compiled assemblies> <folder with Unity's managed assemblies>... [--filter text]
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

internal static class Program
{
    private static int Main(string[] args)
    {
        string filter = null;
        var folders = new List<string>();
        for (int i = 0; i < args.Length; i++) if (args[i] == "--filter") filter = args[++i]; else folders.Add(Path.GetFullPath(args[i]));
        if (folders.Count == 0) { Console.Error.WriteLine("usage: <compiled assemblies> <Unity managed assemblies>... [--filter text]"); return 2; }
        AssemblyLoadContext.Default.Resolving += (context, name) => folders.Select(f => Path.Combine(f, name.Name + ".dll")).Where(File.Exists).Select(context.LoadFromAssemblyPath).FirstOrDefault();
        var tests = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(folders[0], "AvatarTextureOptimizer.Tests.dll"));
        int passed = 0, failed = 0;
        var clock = Stopwatch.StartNew();
        foreach (var type in Types(tests).Where(t => !t.IsAbstract).OrderBy(t => t.FullName, StringComparer.Ordinal))
            foreach (var method in type.GetMethods().OrderBy(m => m.Name, StringComparer.Ordinal))
            {
                if (!Has(type, "CategoryAttribute", "Fast") && !Has(method, "CategoryAttribute", "Fast")) continue;
                foreach (var (name, arguments, expected) in Cases(type, method))
                {
                    if (filter != null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                    var error = Run(type, method, arguments, expected);
                    if (error == null) { passed++; continue; }
                    failed++;
                    Console.WriteLine("FAILED " + name + "\n  " + error.Replace("\n", "\n  "));
                }
            }
        Console.WriteLine($"FAST total={passed + failed} passed={passed} failed={failed} duration={clock.Elapsed.TotalSeconds:0.00}");
        return failed > 0 || passed == 0 ? 1 : 0;
    }

    private static IEnumerable<Type> Types(Assembly assembly)
    {
        try { return assembly.GetTypes(); }
        catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null); } // Fixtures built on types only Unity can load.
    }

    private static bool Has(MemberInfo member, string attribute, string category)
    {
        try { return member.GetCustomAttributesData().Any(a => a.AttributeType.Name == attribute && a.ConstructorArguments.Any(c => Equals(c.Value, category))); }
        catch (CustomAttributeFormatException) { return false; } // A test case with a value of a type only Unity can load.
    }

    private static IEnumerable<(string, object[], object)> Cases(Type type, MethodInfo method)
    {
        string name = type.Name + "." + method.Name;
        foreach (var attribute in method.GetCustomAttributes())
            switch (attribute.GetType().Name)
            {
                case "TestAttribute": yield return (name, Array.Empty<object>(), null); break;
                case "TestCaseAttribute":
                    var given = (object[])attribute.GetType().GetProperty("Arguments").GetValue(attribute);
                    yield return (name + "(" + string.Join(", ", given.Select(a => a ?? "null")) + ")", given, attribute.GetType().GetProperty("ExpectedResult").GetValue(attribute));
                    break;
                case "TestCaseSourceAttribute":
                    var source = (string)attribute.GetType().GetProperty("SourceName").GetValue(attribute);
                    var member = type.GetMember(source, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).First();
                    var values = member is MethodInfo m ? m.Invoke(null, null) : member is PropertyInfo p ? p.GetValue(null) : ((FieldInfo)member).GetValue(null);
                    int n = 0;
                    foreach (var value in (IEnumerable)values)
                        yield return (name + "[" + n++ + "]", value is object[] many ? many : new[] { value }, null);
                    break;
            }
    }

    private static string Run(Type type, MethodInfo method, object[] arguments, object expected)
    {
        object fixture = Activator.CreateInstance(type);
        try
        {
            Each(type, fixture, "SetUpAttribute");
            var types = method.GetParameters();
            var values = arguments.Select((a, i) => a is IConvertible && types[i].ParameterType != a.GetType() && !types[i].ParameterType.IsInstanceOfType(a) && !types[i].ParameterType.IsEnum ? Convert.ChangeType(a, types[i].ParameterType) : a).ToArray();
            object result = method.Invoke(fixture, values);
            return expected != null && !Equals(expected, result) ? "expected " + expected + " but was " + result : null;
        }
        catch (TargetInvocationException e) when (e.InnerException.GetType().Name == "SuccessException") { return null; }
        catch (TargetInvocationException e) { return e.InnerException.GetType().Name + ": " + e.InnerException.Message + "\n" + e.InnerException.StackTrace; }
        finally { Each(type, fixture, "TearDownAttribute"); }
    }

    private static void Each(Type type, object fixture, string attribute)
    {
        foreach (var method in type.GetMethods().Where(m => m.GetCustomAttributes().Any(a => a.GetType().Name == attribute))) method.Invoke(fixture, null);
    }
}
