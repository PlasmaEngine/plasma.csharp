using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace Plasma.ScriptCompiler.ParityTests;

/// \brief The golden test: the same scripts compiled on the SDK path and on the bundled path must agree.
///
/// "SDK path" is the installed .NET SDK's MSBuild evaluating the project; "bundled path" is ProjectModel with the
/// bundled reference assemblies. Both compile with the pinned Roslyn. The evaluated inputs, the diagnostics, the
/// script descriptors and the public API of the produced assembly must all match.
///
/// These tests need a usable .NET SDK. Without one they report that and pass, unless PLASMA_PARITY_REQUIRE_SDK=1, which
/// CI sets so a runner without the SDK cannot turn the gate green by skipping it.
[Collection("Compiler")]
public sealed class ParityTests(ITestOutputHelper output)
{
    private bool SdkMissing(Fixture fixture)
    {
        if (SdkLocator.Resolve(fixture.Root) is not null)
            return false;
        Assert.NotEqual("1", Environment.GetEnvironmentVariable("PLASMA_PARITY_REQUIRE_SDK"));
        output.WriteLine("No usable .NET SDK; the SDK side of the parity test did not run.");
        return true;
    }

    [Fact]
    public void EvaluationMatchesMSBuild()
    {
        using var fixture = new Fixture();
        if (SdkMissing(fixture)) return;
        using JsonDocument sdk = CompilerSession.EvaluateWithMSBuild(Program.Resolve(fixture.Request(Evaluators.Sdk, "unused")));
        using JsonDocument bundled = ProjectModel.Evaluate(fixture.Project, "Development", fixture.Manifest);

        foreach (string property in new[] { "TargetFileName", "AssemblyName", "DefineConstants", "Nullable", "AllowUnsafeBlocks", "LangVersion",
            "OutputType", "TreatWarningsAsErrors", "WarningsAsErrors", "WarningsNotAsErrors", "NoWarn", "WarningLevel", "CheckForOverflowUnderflow",
            "PlasmaSeparateBindings", "GenerateDocumentationFile" })
            Assert.True(Property(sdk, property) == Property(bundled, property),
                $"{property}: SDK '{Property(sdk, property)}', bundled '{Property(bundled, property)}'");

        // User sources resolve to the same files. MSBuild's generated sources live in obj/ and are compared by content.
        Assert.Equal(Paths(sdk, "Compile").Where(IsUserSource), Paths(bundled, "Compile").Where(IsUserSource));
        foreach (string generated in new[] { ".GlobalUsings.g.cs", ".AssemblyInfo.cs" })
        {
            string sdkFile = Paths(sdk, "Compile").Single(p => p.EndsWith(generated, StringComparison.Ordinal));
            string bundledFile = Paths(bundled, "Compile").Single(p => p.EndsWith(generated, StringComparison.Ordinal));
            Assert.Equal(Code(File.ReadAllText(sdkFile)), Code(File.ReadAllText(bundledFile)));
        }

        Assert.Equal(Names(sdk, "ReferencePath"), Names(bundled, "ReferencePath"));
        Assert.Equal(Names(sdk, "Analyzer"), Names(bundled, "Analyzer"));
        Assert.Equal(Paths(sdk, "AdditionalFiles"), Paths(bundled, "AdditionalFiles"));
    }

    [Fact]
    public void CompilesTheSameBothWays()
    {
        using var fixture = new Fixture();
        if (SdkMissing(fixture)) return;
        (BuildResponse sdk, BuildResponse bundled) = BuildBothWays(fixture);
        Assert.True(sdk.Success, sdk.Diagnostics);
        Assert.True(bundled.Success, bundled.Diagnostics);
        Assert.StartsWith("C# compiler path: SDK ", sdk.CompilerPath);
        Assert.StartsWith("C# compiler path: bundled ", bundled.CompilerPath);
        Assert.Equal(Diagnostics(sdk), Diagnostics(bundled));

        string sdkOut = Path.Combine(fixture.Root, "sdk"), bundledOut = Path.Combine(fixture.Root, "bundled");
        Assert.Equal(File.ReadAllText(Path.Combine(sdkOut, "Plasma.ScriptDescriptors.json")), File.ReadAllText(Path.Combine(bundledOut, "Plasma.ScriptDescriptors.json")));
        Assert.Equal(PublicSurface(sdkOut), PublicSurface(bundledOut));
        Assert.Equal(File.ReadAllText(Path.Combine(sdkOut, "PlasmaScripts.xml")), File.ReadAllText(Path.Combine(bundledOut, "PlasmaScripts.xml")));
    }

    [Fact]
    public void ReportsTheSameErrorsBothWays()
    {
        using var fixture = new Fixture();
        if (SdkMissing(fixture)) return;
        // A compile error, and a malformed doc comment that only fails when doc comments are diagnosed (CS1570).
        fixture.Write("Scripts/Broken.cs", "namespace Plasma.ScriptTestGame;\n/// <summary>Unclosed\npublic static class Broken { public static int Value => Missing; }\n");
        (BuildResponse sdk, BuildResponse bundled) = BuildBothWays(fixture);
        Assert.False(sdk.Success);
        Assert.False(bundled.Success);
        Assert.Contains(Diagnostics(bundled), line => line.Contains("CS0103", StringComparison.Ordinal));
        Assert.Contains(Diagnostics(bundled), line => line.Contains("CS1570", StringComparison.Ordinal));
        Assert.Equal(Diagnostics(sdk), Diagnostics(bundled));
    }

    /// Release builds have one compiler path: an installed SDK, even forced through PLASMA_CSHARP_COMPILER=sdk, changes nothing.
    [Fact]
    public void ReleaseBuildIgnoresAnInstalledSdk()
    {
        using var fixture = new Fixture();
        if (SdkMissing(fixture)) return;

        string? previousOverride = Environment.GetEnvironmentVariable("PLASMA_CSHARP_COMPILER");
        string? previousPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            // With the SDK installed and the override asking for it.
            Environment.SetEnvironmentVariable("PLASMA_CSHARP_COMPILER", Evaluators.Sdk);
            BuildRequest withSdk = Program.Resolve(fixture.Request(Evaluators.Auto, "release-sdk") with { Release = true });
            Assert.Equal(Evaluators.Bundled, withSdk.Evaluator);
            Assert.Empty(withSdk.SdkHost);
            Assert.Empty(withSdk.Forced);
            using var first = new CompilerSession();
            BuildResponse sdkMachine = first.Build(withSdk);

            // With no SDK reachable at all.
            Environment.SetEnvironmentVariable("PLASMA_CSHARP_COMPILER", null);
            Environment.SetEnvironmentVariable("PATH", string.Empty);
            Assert.Null(SdkLocator.Resolve(fixture.Root));
            using var second = new CompilerSession();
            BuildResponse noSdk = second.Build(Program.Resolve(fixture.Request(Evaluators.Auto, "release-nosdk") with { Release = true }));

            Assert.True(sdkMachine.Success, sdkMachine.Diagnostics);
            Assert.True(noSdk.Success, noSdk.Diagnostics);
            Assert.StartsWith("C# compiler path: bundled (release build) ", sdkMachine.CompilerPath);
            Assert.Equal(sdkMachine.CompilerPath, noSdk.CompilerPath);
            Assert.Equal(File.ReadAllBytes(Path.Combine(fixture.Root, "release-sdk", "PlasmaScripts.dll")),
                File.ReadAllBytes(Path.Combine(fixture.Root, "release-nosdk", "PlasmaScripts.dll")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PLASMA_CSHARP_COMPILER", previousOverride);
            Environment.SetEnvironmentVariable("PATH", previousPath);
        }
    }

    /// The override only changes editor builds that would otherwise pick automatically.
    [Fact]
    public void OverrideForcesTheEditorPath()
    {
        using var fixture = new Fixture();
        string? previous = Environment.GetEnvironmentVariable("PLASMA_CSHARP_COMPILER");
        try
        {
            Environment.SetEnvironmentVariable("PLASMA_CSHARP_COMPILER", Evaluators.Bundled);
            BuildRequest forced = Program.Resolve(fixture.Request(Evaluators.Auto, "forced"));
            Assert.Equal(Evaluators.Bundled, forced.Evaluator);
            Assert.Equal(Evaluators.Bundled, forced.Forced);

            Environment.SetEnvironmentVariable("PLASMA_CSHARP_COMPILER", "msbuild");
            Assert.Throws<ArgumentException>(() => Program.Resolve(fixture.Request(Evaluators.Auto, "bad")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PLASMA_CSHARP_COMPILER", previous);
        }
    }

    private (BuildResponse Sdk, BuildResponse Bundled) BuildBothWays(Fixture fixture)
    {
        using var sdkSession = new CompilerSession();
        BuildResponse sdk = sdkSession.Build(Program.Resolve(fixture.Request(Evaluators.Sdk, "sdk")));
        using var bundledSession = new CompilerSession();
        BuildResponse bundled = bundledSession.Build(fixture.Request(Evaluators.Bundled, "bundled"));
        output.WriteLine(sdk.Diagnostics);
        output.WriteLine(bundled.Diagnostics);
        return (sdk, bundled);
    }

    private static string Property(JsonDocument evaluation, string name) =>
        evaluation.RootElement.GetProperty("Properties").TryGetProperty(name, out JsonElement value) ? value.GetString() ?? string.Empty : string.Empty;

    private static IEnumerable<JsonElement> Items(JsonDocument evaluation, string type) =>
        evaluation.RootElement.GetProperty("Items").TryGetProperty(type, out JsonElement items) ? items.EnumerateArray() : [];

    private static string[] Paths(JsonDocument evaluation, string type) =>
        Items(evaluation, type).Select(i => Path.GetFullPath(i.GetProperty("FullPath").GetString()!)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    private static string[] Names(JsonDocument evaluation, string type) =>
        Paths(evaluation, type).Select(Path.GetFileName).Select(n => n!).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    private static bool IsUserSource(string path) => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);

    /// Generated source without comments and blank lines: the tools word their headers differently.
    private static string[] Code(string text) =>
        text.Split('\n').Select(l => l.Trim()).Where(l => l.Length != 0 && !l.StartsWith("//", StringComparison.Ordinal)).ToArray();

    /// Error and warning lines; the timing lines and the compiler-path line legitimately differ.
    private static string[] Diagnostics(BuildResponse response) =>
        response.Diagnostics.Split('\n').Select(l => l.Trim())
            .Where(l => l.Length != 0 && !l.StartsWith("C# compiler", StringComparison.Ordinal) && !l.StartsWith("Compiler stages", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToArray();

    /// Every public type and member of the script assembly, as reflection names them.
    private static string[] PublicSurface(string directory)
    {
        var context = new AssemblyLoadContext("parity", isCollectible: true);
        context.Resolving += (ctx, name) =>
        {
            string candidate = Path.Combine(directory, name.Name + ".dll");
            if (File.Exists(candidate)) return ctx.LoadFromAssemblyPath(candidate);
            return AssemblyLoadContext.Default.Assemblies.FirstOrDefault(a => a.GetName().Name == name.Name);
        };
        try
        {
            using var stream = new MemoryStream(File.ReadAllBytes(Path.Combine(directory, "PlasmaScripts.dll")));
            Assembly assembly = context.LoadFromStream(stream);
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            return assembly.GetExportedTypes()
                .SelectMany(type => type.GetMembers(flags).Select(member => $"{type.FullName}::{member}").Prepend(type.FullName!))
                .Order(StringComparer.Ordinal).ToArray();
        }
        finally { context.Unload(); }
    }
}

[CollectionDefinition("Compiler", DisableParallelization = true)]
public sealed class CompilerCollection;
