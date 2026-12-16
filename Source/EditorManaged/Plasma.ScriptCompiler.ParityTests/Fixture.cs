using System.Runtime.CompilerServices;
using System.Text;

namespace Plasma.ScriptCompiler.ParityTests;

/// \brief A script project laid out the way the editor generates one, in a fresh temporary directory.
///
/// The scripts are the package's own test game (Plasma.ScriptTestGame), compiled against the Plasma.ScriptCore and
/// Plasma.Engine.Generator this test was built with - the same roles the package payload plays in a game project.
internal sealed class Fixture : IDisposable
{
    public string Root { get; }
    public string Project => Path.Combine(Root, "PlasmaScripts.csproj");
    public string Manifest => Path.Combine(Root, "Intermediate", "PlasmaBindings.json");

    public Fixture(string? extraProperties = null, string? extraItems = null)
    {
        Root = Path.Combine(Path.GetTempPath(), "PlasmaParity", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(Path.Combine(Root, "Scripts"));
        Directory.CreateDirectory(Path.Combine(Root, "Intermediate"));
        string game = Path.Combine(SourceRoot(), "CSharpPlugin", "Managed", "Plasma.ScriptTestGame");
        foreach (string script in Directory.GetFiles(game, "*.cs"))
            File.Copy(script, Path.Combine(Root, "Scripts", Path.GetFileName(script)));
        File.Copy(Path.Combine(game, "PlasmaBindings.json"), Manifest);
        File.WriteAllText(Path.Combine(Root, "global.json"), "{\"sdk\":{\"version\":\"10.0.301\",\"rollForward\":\"latestFeature\",\"allowPrerelease\":false}}\n");
        File.WriteAllText(Project, GeneratedProject(extraProperties, extraItems), new UTF8Encoding(false));
    }

    public void Write(string relativePath, string contents) => File.WriteAllText(Path.Combine(Root, relativePath), contents);

    public BuildRequest Request(string evaluator, string output, string configuration = "Development") =>
        new(Project, Manifest, configuration, Path.Combine(Root, output), evaluator);

    /// The project text CSharpProjectAsset.cpp writes, with the payload paths pointing at this test's build output.
    private static string GeneratedProject(string? extraProperties, string? extraItems)
    {
        string payload = AppContext.BaseDirectory.Replace('\\', '/').TrimEnd('/');
        return $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <LangVersion>14.0</LangVersion>
                <EnableNETAnalyzers>false</EnableNETAnalyzers>
                <Configurations>Development;Shipping</Configurations>
                <Configuration>Development</Configuration>
                <ImplicitUsings>enable</ImplicitUsings>
                <Nullable>enable</Nullable>
                <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                <GenerateDocumentationFile>true</GenerateDocumentationFile>
                <NoWarn>$(NoWarn);CS1591</NoWarn>
                <EnableDefaultItems>false</EnableDefaultItems>
                <PlasmaSeparateBindings>true</PlasmaSeparateBindings>
                <PlasmaBindingManifest Condition="'$(PlasmaBindingManifest)' == ''">Intermediate/PlasmaBindings.json</PlasmaBindingManifest>
                <PlasmaSourceRoot>$(MSBuildProjectDirectory)</PlasmaSourceRoot>
                <AssemblyName>PlasmaScripts</AssemblyName>
                <RootNamespace>Game.Scripts</RootNamespace>
            {extraProperties}
              </PropertyGroup>

              <PropertyGroup Condition="'$(Configuration)' == 'Development'">
                <Optimize>false</Optimize>
                <DebugSymbols>true</DebugSymbols>
                <DebugType>portable</DebugType>
              </PropertyGroup>
              <PropertyGroup Condition="'$(Configuration)' == 'Shipping'">
                <Optimize>true</Optimize>
              </PropertyGroup>

              <ItemGroup>
                <Compile Include="**/*.cs" Exclude="**/.git/**/*.cs;**/AssetCache/**/*.cs;**/bin/**/*.cs;**/Intermediate/**/*.cs;**/obj/**/*.cs;**/Plugins/**/*.cs;EditorScripts/**/*.cs" />
                <CompilerVisibleProperty Include="PlasmaSourceRoot" />
                <AdditionalFiles Include="$(PlasmaBindingManifest)" />
                <AdditionalFiles Include="$([System.IO.Path]::GetDirectoryName($(PlasmaBindingManifest)))/PlasmaScriptDocs.json" Condition="Exists('$([System.IO.Path]::GetDirectoryName($(PlasmaBindingManifest)))/PlasmaScriptDocs.json')" />
                <Reference Include="Plasma.ScriptCore">
                  <HintPath>{payload}/Plasma.ScriptCore.dll</HintPath>
                  <Private>false</Private>
                </Reference>
                <Analyzer Include="{payload}/Plasma.Engine.Generator.dll" />
            {extraItems}
              </ItemGroup>
            </Project>
            """;
    }

    private static string SourceRoot([CallerFilePath] string path = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", ".."));

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
