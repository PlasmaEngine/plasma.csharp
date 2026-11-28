using System.Diagnostics;

namespace Plasma.ScriptCompiler;

/// The two compiler paths a build request can ask for.
internal static class Evaluators
{
    /// The installed .NET SDK's MSBuild evaluates the project; the persistent compiler still compiles it.
    public const string Sdk = "sdk";
    /// ProjectModel evaluates the project against the bundled reference assemblies. Needs no SDK.
    public const string Bundled = "bundled";
    /// The SDK when a usable one is installed, the bundled path otherwise.
    public const string Auto = "auto";
}

/// A usable SDK: its version and the dotnet launcher that resolved it.
internal sealed record SdkInfo(string Version, string Host);

/// \brief Finds a usable .NET SDK the way `dotnet build` would.
///
/// `dotnet --version`, run in the project directory, applies the project's global.json (version and rollForward) and
/// prints the SDK it resolves, or fails when none satisfies it. Usable means that SDK is a 10.0 SDK at or above the
/// pinned feature band. Running a process keeps this out of the compiler's own runtime: the bundled runtime's
/// hostfxr is never asked to resolve an SDK.
///
/// The compiler client resolves the SDK in the caller's environment and hands the result to the server, which may
/// have been started from a different environment and is never asked to search PATH itself.
internal static class SdkLocator
{
    public static readonly Version Floor = new(10, 0, 301);

    public static SdkInfo? Resolve(string projectDirectory)
    {
        string? host = FindHost();
        if (host is null)
            return null;
        try
        {
            var start = new ProcessStartInfo(host, "--version")
            {
                WorkingDirectory = projectDirectory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            // A DOTNET_ROOT set for the bundled runtime must not redirect the SDK lookup away from the installed SDK.
            start.Environment.Remove("DOTNET_ROOT");
            using Process process = Process.Start(start)!;
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task<string> errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30000)) { process.Kill(entireProcessTree: true); return null; }
            string version = output.GetAwaiter().GetResult().Trim();
            _ = errors.GetAwaiter().GetResult();
            return process.ExitCode == 0 && IsUsable(version) ? new SdkInfo(version, host) : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// The dotnet launcher on PATH, as a shell would find it.
    private static string? FindHost()
    {
        string name = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        foreach (string folder in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(folder.Trim('"'), name);
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    public static bool IsUsable(string version)
    {
        string release = version.Split('-', '+')[0];
        if (version.Contains('-') || !Version.TryParse(release, out Version? parsed))
            return false; // Previews are never selected by the generated global.json either.
        return parsed.Major == Floor.Major && parsed.Minor == Floor.Minor && parsed >= Floor;
    }
}
