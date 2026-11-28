using Xunit;
using Xunit.Abstractions;

namespace Plasma.ScriptCompiler.ParityTests;

/// \brief How a project with NuGet packages ships: vendored once with the SDK, then built by the bundled compiler.
///
/// Needs a usable .NET SDK and the package in reach of NuGet (the local cache or nuget.org).
[Collection("Compiler")]
public sealed class VendoringTests(ITestOutputHelper output)
{
    private const string Package = "<PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.3\" />";

    [Fact]
    public void VendoredPackagesBuildAndShipWithTheBundledCompiler()
    {
        using var fixture = new Fixture(extraItems: "    " + Package);
        if (SdkLocator.Resolve(fixture.Root) is null)
        {
            Assert.NotEqual("1", Environment.GetEnvironmentVariable("PLASMA_PARITY_REQUIRE_SDK"));
            output.WriteLine("No usable .NET SDK; vendoring did not run.");
            return;
        }
        fixture.Write("Scripts/UsesJson.cs", "namespace Plasma.ScriptTestGame;\npublic static class UsesJson { public static string Write(int value) => Newtonsoft.Json.JsonConvert.SerializeObject(value); }\n");

        // Not vendored: a release cannot build it, and says what to do.
        var notVendored = Assert.Throws<ProjectNotSupportedException>(() => Release(fixture, "before"));
        Assert.Contains("<PackageReference> \"Newtonsoft.Json\"", notVendored.Message);
        Assert.Contains("Vendor C# dependencies", notVendored.Message);

        output.WriteLine(Vendoring.Vendor(fixture.Project));
        VendorLock? lockFile = Vendoring.ReadLock(fixture.Root);
        Assert.NotNull(lockFile);
        VendoredPackage json = Assert.Single(lockFile!.Packages, p => p.Id == "Newtonsoft.Json");
        Assert.Equal("13.0.3", json.Version);
        Assert.Equal("MIT", json.License);
        Assert.NotEmpty(json.Compile);
        Assert.NotEmpty(json.Runtime);

        // Vendored: the release build compiles with the bundled compiler and ships the package beside the scripts.
        BuildResponse release = Release(fixture, "release");
        Assert.True(release.Success, release.Diagnostics);
        Assert.StartsWith("C# compiler path: bundled (release build) ", release.CompilerPath);
        Assert.True(File.Exists(Path.Combine(fixture.Root, "release", "Newtonsoft.Json.dll")));

        // A version the lock does not hold is refused rather than silently built against the vendored one.
        File.WriteAllText(fixture.Project, File.ReadAllText(fixture.Project).Replace("13.0.3", "13.0.4"));
        var stale = Assert.Throws<ProjectNotSupportedException>(() => Release(fixture, "stale"));
        Assert.Contains("is vendored at 13.0.3", stale.Message);
        File.WriteAllText(fixture.Project, File.ReadAllText(fixture.Project).Replace("13.0.4", "13.0.3"));

        // A vendored file that changed after vendoring is refused.
        string vendored = Path.Combine(fixture.Root, json.Runtime[0].Path);
        File.AppendAllText(vendored, "tampered");
        var changed = Assert.Throws<ProjectNotSupportedException>(() => Release(fixture, "changed"));
        Assert.Contains("is missing or changed", changed.Message);
    }

    private static BuildResponse Release(Fixture fixture, string output)
    {
        using var session = new CompilerSession();
        return session.Build(Program.Resolve(fixture.Request(Evaluators.Auto, output) with { Release = true }));
    }
}
