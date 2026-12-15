using System.Reflection;
using System.Runtime.CompilerServices;

namespace Plasma.ManagedTests;

/// <summary>
/// The public surface of Plasma.ScriptCore. A change to it shows up as a diff of PublicAPI.Shipped.txt;
/// run the tests with PLASMA_UPDATE_PUBLIC_API=1 to rewrite the file after an intended change.
/// </summary>
public sealed class PublicApiTests
{
    /// <summary>Names a script commonly takes from System or uses for its own types; ScriptCore must not claim them.</summary>
    private static readonly string[] ReservedNames = ["Random", "Math", "Console", "Timer", "Range", "Physics", "Debug", "Task", "Action"];

    [Fact]
    public void ScriptCoreDoesNotClaimCommonNames()
    {
        string[] clashes = typeof(ComponentScript).Assembly.GetExportedTypes()
            .Where(static type => type.Namespace == "Plasma" && ReservedNames.Contains(type.Name))
            .Select(static type => type.FullName!)
            .ToArray();

        Assert.Empty(clashes);
    }

    [Fact]
    public void HandlesPrintWithoutCallingTheEngine()
    {
        var native = new NativeObject(3, 1, NativeObjectKind.Component);

        // Outside a script call every scene property throws, so these would fail if ToString read them.
        Assert.Contains("Native", new Component(native).ToString());
        Assert.Contains("Native", new GameObject(native).ToString());
        Assert.Contains("Native", new World(default).ToString());
    }

    [Fact]
    public void PublicSurfaceMatchesTheShippedSnapshot()
    {
        string actual = string.Join("\n", Describe(typeof(ComponentScript).Assembly)) + "\n";
        string path = Path.Combine(SourceDirectory(), "PublicAPI.Shipped.txt");

        if (Environment.GetEnvironmentVariable("PLASMA_UPDATE_PUBLIC_API") == "1")
        {
            File.WriteAllText(path, actual);
            return;
        }

        Assert.True(File.Exists(path), $"Missing {path}; run with PLASMA_UPDATE_PUBLIC_API=1 to create it.");
        string expected = File.ReadAllText(path).Replace("\r\n", "\n");
        if (expected != actual)
        {
            string[] expectedLines = expected.Split('\n');
            string[] actualLines = actual.Split('\n');
            string added = string.Join("\n  ", actualLines.Except(expectedLines).Take(20));
            string removed = string.Join("\n  ", expectedLines.Except(actualLines).Take(20));
            Assert.Fail($"The public API changed.\nAdded:\n  {added}\nRemoved:\n  {removed}\n" +
                        "Run with PLASMA_UPDATE_PUBLIC_API=1 if the change is intended.");
        }
    }

    private static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    private static IEnumerable<string> Describe(Assembly assembly)
    {
        const BindingFlags members = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        var lines = new List<string>();
        foreach (Type type in assembly.GetExportedTypes())
        {
            string typeName = Name(type);
            lines.Add($"{Kind(type)} {typeName}");
            foreach (MemberInfo member in type.GetMembers(members))
            {
                string? line = member switch
                {
                    ConstructorInfo constructor => $"{typeName}.ctor({Parameters(constructor)})",
                    MethodInfo method when !method.IsSpecialName =>
                        $"{typeName}.{method.Name}{Generic(method)}({Parameters(method)}) -> {Name(method.ReturnType)}",
                    MethodInfo method when method.Name.StartsWith("op_", StringComparison.Ordinal) =>
                        $"{typeName}.{method.Name}({Parameters(method)}) -> {Name(method.ReturnType)}",
                    PropertyInfo property =>
                        $"{typeName}.{property.Name} : {Name(property.PropertyType)}" +
                        (property.GetMethod?.IsPublic == true ? " get" : "") +
                        (property.SetMethod?.IsPublic == true ? " set" : ""),
                    FieldInfo field when !type.IsEnum || !field.IsSpecialName => $"{typeName}.{field.Name} : {Name(field.FieldType)}",
                    EventInfo @event => $"{typeName}.{@event.Name} event {Name(@event.EventHandlerType!)}",
                    _ => null,
                };
                if (line is not null)
                    lines.Add(line);
            }
        }

        return lines.Order(StringComparer.Ordinal);
    }

    private static string Kind(Type type) =>
        type.IsInterface ? "interface" :
        type.IsEnum ? "enum" :
        type.IsValueType ? "struct" :
        typeof(Delegate).IsAssignableFrom(type) ? "delegate" :
        type.IsAbstract && type.IsSealed ? "static class" : "class";

    private static string Generic(MethodInfo method) =>
        method.IsGenericMethodDefinition ? "<" + string.Join(",", method.GetGenericArguments().Select(static argument => argument.Name)) + ">" : "";

    private static string Parameters(MethodBase method) =>
        string.Join(", ", method.GetParameters().Select(static parameter => Name(parameter.ParameterType)));

    private static string Name(Type type)
    {
        if (type.IsGenericParameter)
            return type.Name;
        if (type.IsByRef)
            return "ref " + Name(type.GetElementType()!);
        if (type.IsPointer)
            return Name(type.GetElementType()!) + "*";
        if (type.IsArray)
            return Name(type.GetElementType()!) + "[]";
        if (type.IsGenericType)
        {
            string definition = type.GetGenericTypeDefinition().FullName ?? type.Name;
            definition = definition[..definition.IndexOf('`')];
            return definition + "<" + string.Join(",", type.GetGenericArguments().Select(Name)) + ">";
        }

        return (type.FullName ?? type.Name).Replace('+', '.');
    }
}
