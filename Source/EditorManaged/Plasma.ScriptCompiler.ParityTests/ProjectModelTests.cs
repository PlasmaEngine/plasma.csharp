using System.Text.Json;
using Xunit;

namespace Plasma.ScriptCompiler.ParityTests;

/// ProjectModel on its own: what the bundled path evaluates, and what it refuses. No SDK needed.
[Collection("Compiler")]
public sealed class ProjectModelTests
{
    private static JsonDocument Evaluate(Fixture fixture) => ProjectModel.Evaluate(fixture.Project, "Development", fixture.Manifest);

    private static string Property(JsonDocument evaluation, string name) =>
        evaluation.RootElement.GetProperty("Properties").GetProperty(name).GetString() ?? string.Empty;

    private static string[] FileNames(JsonDocument evaluation, string type) =>
        evaluation.RootElement.GetProperty("Items").GetProperty(type).EnumerateArray()
            .Select(i => Path.GetFileName(i.GetProperty("FullPath").GetString()!)).ToArray();

    [Fact]
    public void GeneratedProjectEvaluatesWithSdkDefaults()
    {
        using var fixture = new Fixture();
        using JsonDocument evaluation = Evaluate(fixture);
        Assert.Equal("PlasmaScripts.dll", Property(evaluation, "TargetFileName"));
        Assert.Equal("14.0", Property(evaluation, "LangVersion"));
        Assert.Equal("1701;1702;CS1591", Property(evaluation, "NoWarn"));
        Assert.StartsWith("TRACE;DEVELOPMENT;NET;NET10_0;NETCOREAPP;", Property(evaluation, "DefineConstants"));
        Assert.Contains("RotatingBeacon.cs", FileNames(evaluation, "Compile"));
        Assert.Contains("PlasmaScripts.GlobalUsings.g.cs", FileNames(evaluation, "Compile"));
        Assert.Contains("System.Runtime.dll", FileNames(evaluation, "ReferencePath"));
        Assert.Contains("Plasma.ScriptCore.dll", FileNames(evaluation, "ReferencePath"));
        Assert.Contains("System.Text.RegularExpressions.Generator.dll", FileNames(evaluation, "Analyzer"));
        Assert.Equal(new[] { "PlasmaBindings.json" }, FileNames(evaluation, "AdditionalFiles"));
    }

    [Fact]
    public void ExcludesAndHiddenOutputsAreNotCompiled()
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(Path.Combine(fixture.Root, "Plugins", "plasma.csharp"));
        fixture.Write("Plugins/plasma.csharp/Vendored.cs", "class Vendored {}");
        Directory.CreateDirectory(Path.Combine(fixture.Root, "bin"));
        fixture.Write("bin/Stale.cs", "class Stale {}");
        using JsonDocument evaluation = Evaluate(fixture);
        Assert.DoesNotContain("Vendored.cs", FileNames(evaluation, "Compile"));
        Assert.DoesNotContain("Stale.cs", FileNames(evaluation, "Compile"));
    }

    [Fact]
    public void UsingItemsAndRemovesApplyToImplicitUsings()
    {
        using var fixture = new Fixture(extraItems: "    <Using Remove=\"System.Net.Http\" />\n    <Using Include=\"System.Numerics\" />\n    <Using Include=\"System.Math\" Static=\"true\" />");
        using JsonDocument evaluation = Evaluate(fixture);
        string usings = File.ReadAllText(Path.Combine(fixture.Root, "obj", "Development", "net10.0", "Plasma", "PlasmaScripts.GlobalUsings.g.cs"));
        Assert.DoesNotContain("System.Net.Http", usings);
        Assert.Contains("global using System.Numerics;", usings);
        Assert.Contains("global using static System.Math;", usings);
    }

    [Fact]
    public void DirectoryBuildPropsPropertyFunctionsEvaluate()
    {
        // The BrickBreaker sample reads its package version out of Editor/Packages.ddl with a regex property function.
        using var fixture = new Fixture(extraProperties: "    <DefineConstants>$(DefineConstants);PKG_$(PlasmaCSharpPackageVersionDefine)</DefineConstants>");
        Directory.CreateDirectory(Path.Combine(fixture.Root, "Editor"));
        fixture.Write("Editor/Packages.ddl", "Package { string %Id{\"plasma.csharp\"} string %Version{\"1.5.0\"} }");
        fixture.Write("Directory.Build.props", """
            <Project>
              <PropertyGroup Condition="Exists('$(MSBuildThisFileDirectory)Editor/Packages.ddl')">
                <PlasmaCSharpPackageVersion>$([System.Text.RegularExpressions.Regex]::Match($([System.IO.File]::ReadAllText('$(MSBuildThisFileDirectory)Editor/Packages.ddl')), '%Id\s*\{\s*&quot;plasma\.csharp&quot;\s*\}\s*string\s*%Version\s*\{\s*&quot;([^&quot;]+)&quot;').Groups[1].Value)</PlasmaCSharpPackageVersion>
                <PlasmaCSharpPackageVersionDefine>$([System.Text.RegularExpressions.Regex]::Replace($(PlasmaCSharpPackageVersion), '\.', '_'))</PlasmaCSharpPackageVersionDefine>
              </PropertyGroup>
            </Project>
            """);
        using JsonDocument evaluation = Evaluate(fixture);
        Assert.Contains("PKG_1_5_0", Property(evaluation, "DefineConstants").Split(';'));
    }

    [Theory]
    [InlineData("<PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.3\" />", "PackageReference> \"Newtonsoft.Json\"")]
    [InlineData("<ProjectReference Include=\"../Other/Other.csproj\" />", "ProjectReference> \"../Other/Other.csproj\"")]
    [InlineData("<EmbeddedResource Include=\"Strings.resx\" />", "EmbeddedResource")]
    public void ItemsOnlyTheSdkCanBuildAreNamed(string item, string expected)
    {
        using var fixture = new Fixture(extraItems: "    " + item);
        var failure = Assert.Throws<ProjectNotSupportedException>(() => Evaluate(fixture).Dispose());
        Assert.Contains(expected, failure.Message);
        Assert.Contains("PlasmaScripts.csproj, line", failure.Message);
    }

    [Fact]
    public void CustomTargetsAreRefused()
    {
        using var fixture = new Fixture();
        fixture.Write("Directory.Build.targets", "<Project><Target Name=\"Stamp\" BeforeTargets=\"Build\" /></Project>");
        var failure = Assert.Throws<ProjectNotSupportedException>(() => Evaluate(fixture).Dispose());
        Assert.Contains("<Target>", failure.Message);
        Assert.Contains("Directory.Build.targets", failure.Message);
    }

    [Theory]
    [InlineData("10.0.301", true)]
    [InlineData("10.0.402", true)]
    [InlineData("10.0.200", false)]
    [InlineData("9.0.313", false)]
    [InlineData("11.0.100", false)]
    [InlineData("10.0.400-preview.1", false)]
    public void SdkFloorIsTheGeneratedGlobalJson(string version, bool usable) => Assert.Equal(usable, SdkLocator.IsUsable(version));
}
